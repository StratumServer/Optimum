using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.GameContent;
using Xunit;

namespace Optimum.Tests;

public sealed class OptimumProfilerTypeNamesTests
{
    private sealed class CapturingOwner
    {
        private readonly int bias = 1;
        public Func<int> Make(int threshold) => () => threshold + bias;
    }

    // Four classes with the same shape, so the compiler gives their closures the same name.
    private sealed class SharedNameOne { public Func<int> Make(int one) => () => one; }
    private sealed class SharedNameTwo { public Func<int> Make(int two) => () => two; }
    private sealed class SharedNameThree { public Func<int> Make(int three) => () => three; }
    private sealed class SharedNameFour { public Func<int> Make(int four) => () => four; }

    private sealed class GenericOwner<T>
    {
        public Func<T> Make(T genericValue) => () => genericValue;
    }

    private static class AllocatingOwner
    {
        public static IEnumerable<int> UniqueAllocatingIteratorForTypeNamesTest()
        {
            yield return 1;
        }
    }

    private static class ColdBucketAllocatingOwner
    {
        public static IEnumerable<int> UniqueColdBucketIteratorForExportTest()
        {
            yield return 1;
        }
    }

    private static class SessionExportAllocatingOwner
    {
        public static IEnumerable<int> UniqueSessionExportIteratorForTest()
        {
            yield return 1;
        }
    }

    private sealed class GenericIteratorOwner
    {
        public IEnumerable<T> UniqueGenericIteratorForTypeNamesTest<T>(T value)
        {
            yield return value;
        }
    }

    private sealed class IteratorOwner
    {
        public IEnumerable<int> UniqueIteratorForTypeNamesTest()
        {
            yield return 1;
        }
    }

    private static Type ClosureOf(Type owner, string capturedVariable) =>
        owner.GetNestedTypes(BindingFlags.NonPublic).Single(t => t.GetField(capturedVariable) != null);

    private static Type StateMachineOf(Type owner, string methodName) =>
        owner.GetNestedTypes(BindingFlags.NonPublic).Single(t => t.Name.StartsWith($"<{methodName}>", StringComparison.Ordinal));

    [Fact]
    public void NamesTheClassAndCapturedVariablesOfASingleCandidate()
    {
        Type closure = ClosureOf(typeof(CapturingOwner), "threshold");

        Assert.Equal(
            $"{closure.Name} (in {typeof(CapturingOwner).FullName}, captures this, threshold)",
            OptimumProfilerTypeNames.Describe(closure.Name, [closure]));
    }

    [Fact]
    public void ListsEveryClassThatSharesAClosureName()
    {
        Type one = ClosureOf(typeof(SharedNameOne), "one");
        Type two = ClosureOf(typeof(SharedNameTwo), "two");
        Assert.Equal(one.Name, two.Name);

        string description = OptimumProfilerTypeNames.Describe(one.Name, [one, two]);

        Assert.Equal(
            $"{one.Name} (one of 2 classes: {typeof(SharedNameOne).FullName} captures one; {typeof(SharedNameTwo).FullName} captures two)",
            description);
    }

    [Fact]
    public void ShowsTheFirstThreeOwnersAndTheTotalWhenThereAreMore()
    {
        Type[] closures =
        [
            ClosureOf(typeof(SharedNameOne), "one"), ClosureOf(typeof(SharedNameTwo), "two"),
            ClosureOf(typeof(SharedNameThree), "three"), ClosureOf(typeof(SharedNameFour), "four"),
        ];

        string description = OptimumProfilerTypeNames.Describe(closures[0].Name, closures);

        Assert.Contains("(one of 4 classes, first 3: ", description);
        Assert.Contains("SharedNameFour", description);
        Assert.DoesNotContain("SharedNameTwo", description);
    }

    [Fact]
    public void PicksTheExactClassFromTheMethodTableAddressWhenNamesAreShared()
    {
        Type one = ClosureOf(typeof(SharedNameOne), "one");
        Type two = ClosureOf(typeof(SharedNameTwo), "two");

        Assert.Equal(
            $"{one.Name} (in {typeof(SharedNameOne).FullName}, captures one)",
            OptimumProfilerTypeNames.Describe(one.Name, [one, two], one.TypeHandle.Value.ToInt64()));
        Assert.Equal(
            $"{two.Name} (in {typeof(SharedNameTwo).FullName}, captures two)",
            OptimumProfilerTypeNames.Describe(two.Name, [one, two], two.TypeHandle.Value.ToInt64()));
    }

    [Fact]
    public void KeepsTheBareNameWhenTheAddressIsNotOneTheIndexHolds()
    {
        Type one = ClosureOf(typeof(SharedNameOne), "one");
        Type two = ClosureOf(typeof(SharedNameTwo), "two");
        Type anotherName = StateMachineOf(typeof(IteratorOwner), "UniqueIteratorForTypeNamesTest");
        Assert.NotEqual(one.Name, anotherName.Name);

        // A type outside the index, such as a framework closure, may share the name: do not blame a game class.
        Assert.Equal(one.Name, OptimumProfilerTypeNames.Describe(one.Name, [one, two], typeId: 12345));
        Assert.Equal(one.Name, OptimumProfilerTypeNames.Describe(one.Name, [one, two, anotherName], anotherName.TypeHandle.Value.ToInt64()));
    }

    [Fact]
    public void ListsTheGenericCandidatesWhenAGenericInstantiationHasItsOwnAddress()
    {
        Type generic = ClosureOf(typeof(GenericOwner<>), "genericValue");
        Type one = ClosureOf(typeof(SharedNameOne), "one");

        string description = OptimumProfilerTypeNames.Describe(generic.Name.Split('`')[0], [generic, one], typeId: 12345);

        Assert.Contains("OptimumProfilerTypeNamesTests+GenericOwner", description);
        Assert.Contains("captures genericValue", description);
        Assert.DoesNotContain("SharedNameOne", description);
    }

    [Fact]
    public void ReportsWhetherTheLabelIsFinalBeforeAndAfterTheIndexIsReady()
    {
        Type stateMachine = StateMachineOf(typeof(IteratorOwner), "UniqueIteratorForTypeNamesTest");
        var names = new OptimumProfilerTypeNames();

        Assert.False(names.TryDescribe(stateMachine.Name, 0, out string early));
        Assert.Equal(stateMachine.Name, early);
        Assert.True(names.TryDescribe("System.String", 0, out string ordinary));
        Assert.Equal("System.String", ordinary);

        names.StartIndexing();
        Assert.True(SpinWait.SpinUntil(() => names.TryDescribe(stateMachine.Name, 0, out _), TimeSpan.FromSeconds(60)));
        Assert.True(names.TryDescribe(stateMachine.Name, 0, out string late));
        Assert.Equal($"{stateMachine.Name} (in {typeof(IteratorOwner).FullName})", late);
    }

    [Fact]
    public void GroupsBucketsThatShareALabelAndKeepsTheLargestRows()
    {
        List<ProfilerAllocTypeEntry> rows = OptimumRuntimeEventListener.TopRows(
        [
            ("<>c__DisplayClass1_0", 100, 1, 10),
            ("System.String", 500, 5, 0),
            ("<>c__DisplayClass1_0", 300, 3, 0),
            ("System.Int32[]", 50, 1, 0),
        ], maxTypes: 2, total: 1000);

        Assert.Equal(["System.String", "<>c__DisplayClass1_0"], rows.Select(r => r.TypeName));
        Assert.Equal(400, rows[1].Bytes);
        Assert.Equal(4, rows[1].Ticks);
        Assert.Equal(10, rows[1].LohBytes);
        Assert.Equal(40.0, rows[1].SharePct, 3);
    }

    [Fact]
    public void NamesTheOwnerOfAnIteratorAndKeepsTheGenericSuffix()
    {
        Type stateMachine = StateMachineOf(typeof(IteratorOwner), "UniqueIteratorForTypeNamesTest");

        Assert.Equal(
            $"{stateMachine.Name}[System.Int32] (in {typeof(IteratorOwner).FullName})",
            OptimumProfilerTypeNames.Describe(stateMachine.Name + "[System.Int32]", [stateMachine]));
    }

    [Fact]
    public void ResolvesAStateMachineNameThatCarriesAnArityMark()
    {
        Type stateMachine = typeof(GenericIteratorOwner).GetNestedTypes(BindingFlags.NonPublic)
            .Single(t => t.Name.StartsWith("<UniqueGenericIteratorForTypeNamesTest>", StringComparison.Ordinal));
        Assert.Contains('`', stateMachine.Name);

        string description = OptimumProfilerTypeNames.Describe(stateMachine.Name + "[System.Int32]", [stateMachine]);

        Assert.Contains("OptimumProfilerTypeNamesTests+GenericIteratorOwner", description);
        Assert.DoesNotContain("`", description);
    }

    [Fact]
    public void LeavesGenericArityMarksOutOfTheOwnerName()
    {
        Type closure = ClosureOf(typeof(GenericOwner<>), "genericValue");

        string description = OptimumProfilerTypeNames.Describe(closure.Name, [closure]);

        Assert.Contains("OptimumProfilerTypeNamesTests+GenericOwner", description);
        Assert.DoesNotContain("`", description);
    }

    [Theory]
    [InlineData("System.String")]
    [InlineData("Entry[System.Int64][]")]
    [InlineData("<>c__DisplayClass999_0")]
    [InlineData("<unknown>")]
    [InlineData("<other>")]
    public void LeavesOrdinaryAndUnknownNamesAlone(string name)
    {
        Type closure = ClosureOf(typeof(CapturingOwner), "threshold");

        Assert.Same(name, OptimumProfilerTypeNames.Describe(name, [closure]));
    }

    [Fact]
    public void ReturnsTheBareNameUntilTheLoadedAssemblyIndexIsReadyAndAfterItIsReleased()
    {
        // The test assembly is loaded and is not a framework assembly, and this iterator name is unique in it.
        Type stateMachine = StateMachineOf(typeof(IteratorOwner), "UniqueIteratorForTypeNamesTest");
        var names = new OptimumProfilerTypeNames();

        Assert.Equal(stateMachine.Name, names.Describe(stateMachine.Name));

        names.StartIndexing();
        Assert.True(SpinWait.SpinUntil(() => names.Describe(stateMachine.Name) != stateMachine.Name, TimeSpan.FromSeconds(60)),
            "the index was not published");
        Assert.Equal($"{stateMachine.Name} (in {typeof(IteratorOwner).FullName})", names.Describe(stateMachine.Name));

        names.Release();
        Assert.Equal(stateMachine.Name, names.Describe(stateMachine.Name));
    }

    [Fact]
    public void TheListenerSeparatesClosuresThatShareANameAndNamesEachExactlyEndToEnd()
    {
        Type one = ClosureOf(typeof(SharedNameOne), "one");
        Type two = ClosureOf(typeof(SharedNameTwo), "two");
        Assert.Equal(one.Name, two.Name);
        string expectedOne = $"{one.Name} (in {typeof(SharedNameOne).FullName}, captures one)";
        string expectedTwo = $"{two.Name} (in {typeof(SharedNameTwo).FullName}, captures two)";
        using var listener = new OptimumRuntimeEventListener();

        // Thousands of closures in this assembly share this name, so only the method table address can tell
        // these two apart. Allocate in rounds until both show up.
        long total = 0;
        bool found = SpinWait.SpinUntil(() =>
        {
            for (int i = 0; i < 50_000; i++)
            {
                total += new SharedNameOne().Make(i)() + new SharedNameTwo().Make(i)();
            }
            var names = listener.GetSnapshot(2048).TopTypes.Select(t => t.TypeName).ToList();
            return names.Contains(expectedOne) && names.Contains(expectedTwo);
        }, TimeSpan.FromSeconds(90));

        List<string> labels = listener.GetSnapshot(2048).TopTypes.Select(t => t.TypeName).ToList();
        Assert.True(found, $"expected '{expectedOne}' and '{expectedTwo}' as separate rows; total {total}; other bucket present: {labels.Contains("<other>")}");
    }

    [Fact]
    public void TheListenerReportsAnAllocatedStateMachineWithItsOwnerEndToEnd()
    {
        Type stateMachine = StateMachineOf(typeof(AllocatingOwner), "UniqueAllocatingIteratorForTypeNamesTest");
        string expected = $"{stateMachine.Name} (in {typeof(AllocatingOwner).FullName})";
        using var listener = new OptimumRuntimeEventListener();

        // Sampled once per roughly 100 KB, and delivered in batches on a dispatcher thread, so allocate in
        // rounds until the sample shows up instead of assuming a fixed amount.
        long total = 0;
        bool found = SpinWait.SpinUntil(() =>
        {
            for (int i = 0; i < 50_000; i++)
            {
                foreach (int value in AllocatingOwner.UniqueAllocatingIteratorForTypeNamesTest())
                {
                    total += value;
                }
            }
            return listener.GetSnapshot(2048).TopTypes.Any(t => t.TypeName == expected);
        }, TimeSpan.FromSeconds(90));

        Assert.True(found, $"no sampled allocation was reported as '{expected}'; total {total}");
    }

    public class StubProxy : DispatchProxy
    {
        internal System.Func<MethodInfo, object?[]?, object?> Handler = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null)
            {
                return null;
            }
            object? result = Handler(targetMethod, args);
            if (result != null || !targetMethod.ReturnType.IsValueType || targetMethod.ReturnType == typeof(void))
            {
                return result;
            }
            return Activator.CreateInstance(targetMethod.ReturnType);
        }
    }

    private static T CreateStub<T>(System.Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, StubProxy>();
        ((StubProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    private static ICoreClientAPI CreateMinimalClientApiStub()
    {
        var intSettings = CreateStub<ISettingsClass<int>>((method, args) =>
            method.Name == "get_Item" && args?.Length == 1 && args[0] is string key
                ? (key == "maxFps" ? 241 : 0)
                : null);
        var settings = CreateStub<ISettings>((method, _) => method.Name == "get_Int" ? intSettings : null);
        var logger = CreateStub<ILogger>((_, _) => null);
        var events = CreateStub<IClientEventAPI>((_, _) => null);
        var world = CreateStub<IClientWorldAccessor>((_, _) => null);
        return CreateStub<ICoreClientAPI>((method, _) => method.Name switch
        {
            "get_Settings" => settings,
            "get_Logger" => logger,
            "get_Event" => events,
            "get_World" => world,
            _ => null,
        });
    }

    [Fact]
    public void PreCapturedRuntimeSnapshotPreservesUncachedOwnerNamesAfterListenerDispose()
    {
        Type probeStateMachine = StateMachineOf(typeof(AllocatingOwner), "UniqueAllocatingIteratorForTypeNamesTest");
        string probeExpected = $"{probeStateMachine.Name} (in {typeof(AllocatingOwner).FullName})";
        Type coldStateMachine = StateMachineOf(typeof(ColdBucketAllocatingOwner), "UniqueColdBucketIteratorForExportTest");
        string coldExpected = $"{coldStateMachine.Name} (in {typeof(ColdBucketAllocatingOwner).FullName})";

        using var probeListener = new OptimumRuntimeEventListener();
        using var unfixedListener = new OptimumRuntimeEventListener();
        using var preCapturedListener = new OptimumRuntimeEventListener();

        // Wait until all listeners' background type-name indexes are ready using a separate type
        // (probeStateMachine) without ever calling GetSnapshot on the target listeners for coldStateMachine.
        long warmupTotal = 0;
        bool indexReady = SpinWait.SpinUntil(() =>
        {
            for (int i = 0; i < 50_000; i++)
            {
                foreach (int value in AllocatingOwner.UniqueAllocatingIteratorForTypeNamesTest())
                {
                    warmupTotal += value;
                }
            }
            return probeListener.GetSnapshot(2048).TopTypes.Any(t => t.TypeName == probeExpected)
                && unfixedListener.GetSnapshot(2048).TopTypes.Any(t => t.TypeName == probeExpected)
                && preCapturedListener.GetSnapshot(2048).TopTypes.Any(t => t.TypeName == probeExpected);
        }, TimeSpan.FromSeconds(90));
        Assert.True(indexReady, $"index did not publish probe '{probeExpected}'; total {warmupTotal}");

        // Now allocate coldStateMachine while polling ONLY probeListener until it is well inside
        // BuildSnapshot's top-16 cutoff (even under parallel test allocations), so unfixedListener
        // and preCapturedListener record coldStateMachine with an uncached (cold) TypeBucket.Label.
        long coldTotal = 0;
        bool coldSampled = SpinWait.SpinUntil(() =>
        {
            for (int i = 0; i < 200_000; i++)
            {
                foreach (int value in ColdBucketAllocatingOwner.UniqueColdBucketIteratorForExportTest())
                {
                    coldTotal += value;
                }
            }
            return probeListener.GetSnapshot(8).TopTypes.Any(t => t.TypeName == coldExpected);
        }, TimeSpan.FromSeconds(90));
        Assert.True(coldSampled, $"cold iterator '{coldExpected}' did not reach top 8; total {coldTotal}");

        // 1. Reproduce #892 on the unfixed path: dispose before calling GetSnapshot.
        // Without pre-capture, BuildSnapshot reads the disposed listener whose index was released
        // and falls back to the bare compiler-generated name.
        unfixedListener.Dispose();

        // 2. Fixed path: capture RuntimeSnapshot before Dispose().
        ProfilerRuntimeSnapshot preCaptured = preCapturedListener.GetSnapshot(16);
        preCapturedListener.Dispose();

        var samples = new[]
        {
            new ProfilerFrameSample
            {
                FrameIndex = 1,
                FrameMs = 16.0,
                CpuRenderMs = 4.0,
                OutsideRenderMs = 12.0,
                HasGpu = true,
                GpuSpanMs = 10.0,
            },
        };

        var unfixedContext = new ProfilerSnapshotContext(
            FrameLimiterActive: false,
            LimiterIntervalMs: 0,
            GlCountersEnabled: false,
            IsRecording: false,
            RecordingTruncated: false,
            RecordingElapsedSec: 0,
            RecordingTargetSec: 0,
            LastExportPath: "",
            Instrumentation: "probes, gpu-timestamps, gc-apis, event-listener, frame-profiler, optimum-metrics",
            Listener: unfixedListener,
            Markers: Array.Empty<ProfilerMarkerStat>());
        var unfixedInput = new ProfilerSnapshotInput(samples, new ProfilerCensusSnapshot(), unfixedContext, samples.Length, pooled: false);
        OptimumProfilerSnapshot unfixedBuilt = OptimumProfilerSession.BuildSnapshot(unfixedInput);
        unfixedInput.Return();

        Assert.Contains(unfixedBuilt.Runtime.TopTypes, t => t.TypeName == coldStateMachine.Name);
        Assert.DoesNotContain(unfixedBuilt.Runtime.TopTypes, t => t.TypeName == coldExpected);

        // Fixed export context: Listener is null and RuntimeSnapshot holds the pre-captured labels.
        var fixedContext = unfixedContext with { Listener = null, RuntimeSnapshot = preCaptured };
        var fixedInput = new ProfilerSnapshotInput(samples, new ProfilerCensusSnapshot(), fixedContext, samples.Length, pooled: false);
        OptimumProfilerSnapshot fixedBuilt = OptimumProfilerSession.BuildSnapshot(fixedInput);
        fixedInput.Return();

        Assert.Contains(fixedBuilt.Runtime.TopTypes, t => t.TypeName == coldExpected);

        // Precedence check: when both RuntimeSnapshot and a disposed Listener are present,
        // RuntimeSnapshot wins instead of falling back to the disposed listener.
        var precedenceContext = unfixedContext with { RuntimeSnapshot = preCaptured };
        var precedenceInput = new ProfilerSnapshotInput(samples, new ProfilerCensusSnapshot(), precedenceContext, samples.Length, pooled: false);
        OptimumProfilerSnapshot precedenceBuilt = OptimumProfilerSession.BuildSnapshot(precedenceInput);
        precedenceInput.Return();

        Assert.Contains(precedenceBuilt.Runtime.TopTypes, t => t.TypeName == coldExpected);
    }

    [Fact]
    public void SessionCaptureExportContextResolvesColdClosuresBeforeStopAllDisposesListener()
    {
        Type stateMachine = StateMachineOf(typeof(SessionExportAllocatingOwner), "UniqueSessionExportIteratorForTest");
        string expected = $"{stateMachine.Name} (in {typeof(SessionExportAllocatingOwner).FullName})";

        using var session = new OptimumProfilerSession(CreateMinimalClientApiStub());
        // HUD-only session has extended == false (runtimeListener == null): export must succeed with empty TopTypes.
        session.SetHudOpen(true);
        ProfilerSnapshotContext hudExport = session.CaptureExportContext(out _);
        Assert.Null(hudExport.Listener);
        Assert.NotNull(hudExport.RuntimeSnapshot);
        Assert.Empty(hudExport.RuntimeSnapshot!.TopTypes);
        session.StopAll();

        // Recording with UI and HUD closed (exact #892 scenario).
        Assert.True(session.StartRecording(10, outDirOverride: null, onComplete: null));
        using var probeListener = new OptimumRuntimeEventListener();
        long total = 0;
        // Allocate enough of SessionExportAllocatingOwner's iterator that it lands in Top 16
        // while also giving the session's listener time to finish background assembly indexing.
        bool sampled = SpinWait.SpinUntil(() =>
        {
            for (int i = 0; i < 200_000; i++)
            {
                foreach (int value in SessionExportAllocatingOwner.UniqueSessionExportIteratorForTest())
                {
                    total += value;
                }
            }
            return probeListener.GetSnapshot(8).TopTypes.Any(t => t.TypeName == expected);
        }, TimeSpan.FromSeconds(90));
        Assert.True(sampled, $"session export iterator '{expected}' did not reach top 8; total {total}");

        // Wait briefly if the session's own background index is still building right after probeListener finished.
        ProfilerSnapshotContext exportContext = session.CaptureExportContext(out _);
        if (!exportContext.RuntimeSnapshot!.TopTypes.Any(t => t.TypeName == expected))
        {
            bool resolved = SpinWait.SpinUntil(() =>
            {
                exportContext = session.CaptureExportContext(out _);
                return exportContext.RuntimeSnapshot!.TopTypes.Any(t => t.TypeName == expected);
            }, TimeSpan.FromSeconds(30));
            Assert.True(resolved, $"session CaptureExportContext did not resolve '{expected}'");
        }

        // Immediately tear down the session (simulating FinishRecording -> SyncLifecycle -> Dispose)
        // before building the snapshot on a background export worker.
        session.StopAll();

        Assert.Null(exportContext.Listener);
        Assert.NotNull(exportContext.RuntimeSnapshot);

        var samples = new[]
        {
            new ProfilerFrameSample { FrameIndex = 1, FrameMs = 16.0, CpuRenderMs = 4.0, OutsideRenderMs = 12.0, HasGpu = true, GpuSpanMs = 10.0 },
        };
        var input = new ProfilerSnapshotInput(samples, new ProfilerCensusSnapshot(), exportContext, samples.Length, pooled: false);
        OptimumProfilerSnapshot built = OptimumProfilerSession.BuildSnapshot(input);
        input.Return();

        Assert.Contains(built.Runtime.TopTypes, t => t.TypeName == expected);
    }
}
