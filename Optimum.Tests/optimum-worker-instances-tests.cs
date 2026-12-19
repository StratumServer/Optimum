using System;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

public class OptimumWorkerInstancesTests
{
    [Fact]
    public void SlotsReturnDistinctInstances()
    {
        var pool = new OptimumWorkerInstances<TestWorkerState>(4);
        Assert.Equal(4, pool.SlotCount);

        var a = pool.Get(0);
        var b = pool.Get(1);
        var c = pool.Get(2);
        var d = pool.Get(3);

        Assert.NotSame(a, b);
        Assert.NotSame(b, c);
        Assert.NotSame(c, d);
    }

    [Fact]
    public void SameSlotReturnsSameReference()
    {
        var pool = new OptimumWorkerInstances<TestWorkerState>(3);
        Assert.Same(pool.Get(1), pool.Get(1));
        Assert.Same(pool.Get(0), pool.Get(0));
    }

    [Fact]
    public void MutatingOneSlotDoesNotAffectAnother()
    {
        var pool = new OptimumWorkerInstances<TestWorkerState>(2);

        pool.Get(0).Counter = 42;
        Assert.Equal(0, pool.Get(1).Counter);
    }

    [Fact]
    public void OutOfRangeThrows()
    {
        var pool = new OptimumWorkerInstances<TestWorkerState>(2);
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Get(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Get(2));
    }

    [Fact]
    public void ZeroSlotCountThrows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OptimumWorkerInstances<TestWorkerState>(0));
    }

    [Fact]
    public void FactoryConstructorBuildsDistinct()
    {
        var pool = new OptimumWorkerInstances<TestWorkerState>(3, i => new TestWorkerState { Counter = i * 10 });
        Assert.Equal(0, pool.Get(0).Counter);
        Assert.Equal(10, pool.Get(1).Counter);
        Assert.Equal(20, pool.Get(2).Counter);
        Assert.NotSame(pool.Get(0), pool.Get(1));
    }

    [Fact]
    public void FactoryReturningNullThrows()
    {
        Assert.Throws<InvalidOperationException>(() => new OptimumWorkerInstances<TestWorkerState>(2, _ => null!));
    }

    [Fact]
    public void DeferredSecondarySlotsMaterializeOnlySlotZeroUntilRequested()
    {
        int calls = 0;
        var pool = new OptimumWorkerInstances<TestWorkerState>(4, i =>
        {
            Interlocked.Increment(ref calls);
            return new TestWorkerState { Counter = i * 10 };
        }, deferSecondarySlots: true);

        Assert.Equal(1, calls);
        Assert.NotNull(pool.GetIfCreated(0));
        Assert.Equal(0, pool.Get(0).Counter);
        Assert.Null(pool.GetIfCreated(1));
        Assert.Null(pool.GetIfCreated(2));
        Assert.Null(pool.GetIfCreated(3));
        Assert.Throws<InvalidOperationException>(() => pool.Get(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.GetIfCreated(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.GetIfCreated(4));

        // Slot 0 already exists so GetOrCreate returns it without invoking the factory again.
        Assert.Same(pool.Get(0), pool.GetOrCreate(0, _ => throw new InvalidOperationException("Should not invoke factory for slot 0.")));

        var slot2 = pool.GetOrCreate(2, i =>
        {
            Interlocked.Increment(ref calls);
            return new TestWorkerState { Counter = i * 100 };
        });
        Assert.Equal(2, calls);
        Assert.Equal(200, slot2.Counter);
        Assert.Same(slot2, pool.Get(2));
        Assert.Same(slot2, pool.GetIfCreated(2));
        Assert.Same(slot2, pool.GetOrCreate(2, _ => throw new InvalidOperationException("Should not invoke factory again.")));
        Assert.Throws<InvalidOperationException>(() => pool.GetOrCreate(1, _ => null!));
        Assert.Throws<ArgumentNullException>(() => pool.GetOrCreate(1, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.GetOrCreate(-1, i => new TestWorkerState { Counter = i }));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.GetOrCreate(4, i => new TestWorkerState { Counter = i }));
    }

    [Fact]
    public void ThreeArgConstructor_HandlesSingleSlotEagerModeAndValidation()
    {
        var single = new OptimumWorkerInstances<TestWorkerState>(1, i => new TestWorkerState { Counter = i + 5 }, deferSecondarySlots: true);
        Assert.Equal(5, single.Get(0).Counter);

        var eager = new OptimumWorkerInstances<TestWorkerState>(3, i => new TestWorkerState { Counter = i + 1 }, deferSecondarySlots: false);
        Assert.NotNull(eager.GetIfCreated(0));
        Assert.NotNull(eager.GetIfCreated(1));
        Assert.NotNull(eager.GetIfCreated(2));

        Assert.Throws<ArgumentOutOfRangeException>(() => new OptimumWorkerInstances<TestWorkerState>(0, _ => new TestWorkerState(), deferSecondarySlots: true));
        Assert.Throws<ArgumentNullException>(() => new OptimumWorkerInstances<TestWorkerState>(2, null!, deferSecondarySlots: true));
        Assert.Throws<InvalidOperationException>(() => new OptimumWorkerInstances<TestWorkerState>(2, _ => null!, deferSecondarySlots: true));
    }

    [Fact]
    public async Task GetOrCreate_InvokesFactoryOnceAndPublishesSingleInstanceAcrossConcurrentCallers()
    {
        var pool = new OptimumWorkerInstances<TestWorkerState>(2, i => new TestWorkerState { Counter = i }, deferSecondarySlots: true);
        using var gate = new ManualResetEventSlim(false);
        int factoryCalls = 0;
        var tasks = new Task<TestWorkerState>[8];
        for (int t = 0; t < tasks.Length; t++)
        {
            int captured = t + 10;
            tasks[t] = Task.Run(() =>
            {
                gate.Wait();
                return pool.GetOrCreate(1, _ =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    Thread.Sleep(5);
                    return new TestWorkerState { Counter = captured };
                });
            });
        }
        gate.Set();
        TestWorkerState[] results = await Task.WhenAll(tasks);

        Assert.Equal(1, factoryCalls);
        TestWorkerState winner = pool.Get(1);
        foreach (var result in results)
        {
            Assert.Same(winner, result);
        }
    }

    internal class TestWorkerState
    {
        public int Counter { get; set; }
    }
}
