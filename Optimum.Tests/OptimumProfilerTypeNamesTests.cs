using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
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
}
