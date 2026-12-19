using System;
using System.Threading;

namespace Vintagestory.API.Config;

/// <summary>
/// Pre-built pool of N instances of <typeparamref name="T"/>, indexed by worker
/// slot. Workers get a full object copy rather than ThreadLocal field-by-field
/// conversion, which preserves reflection-visible field names and avoids the
/// "value fetched once, used after a thread hop" bug class.
/// </summary>
internal sealed class OptimumWorkerInstances<T> where T : class
{
    private readonly T?[] _instances;
    private readonly object _initLock = new();

    /// <summary>Number of pre-allocated slots.</summary>
    public int SlotCount => _instances.Length;

    /// <summary>
    /// Create the pool with <paramref name="slotCount"/> pre-built instances.
    /// </summary>
    public OptimumWorkerInstances(int slotCount)
    {
        if (slotCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(slotCount), "Must be at least 1.");

        _instances = new T?[slotCount];
        for (int i = 0; i < slotCount; i++)
            _instances[i] = Activator.CreateInstance<T>() ?? throw new InvalidOperationException($"Could not create worker instance for slot {i}.");
    }

    /// <summary>
    /// Create the pool with <paramref name="slotCount"/> instances built by
    /// <paramref name="factory"/>. Use when T needs constructor arguments.
    /// </summary>
    public OptimumWorkerInstances(int slotCount, Func<int, T> factory)
        : this(slotCount, factory, deferSecondarySlots: false)
    {
    }

    /// <summary>
    /// Create the pool with <paramref name="slotCount"/> slots built by
    /// <paramref name="factory"/>. When <paramref name="deferSecondarySlots"/>
    /// is true, only slot 0 is materialized immediately and slots 1..N-1 are
    /// left null until initialized via <see cref="GetOrCreate"/>.
    /// </summary>
    public OptimumWorkerInstances(int slotCount, Func<int, T> factory, bool deferSecondarySlots)
    {
        if (slotCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(slotCount), "Must be at least 1.");
        if (factory == null)
            throw new ArgumentNullException(nameof(factory));

        _instances = new T?[slotCount];
        int eagerCount = deferSecondarySlots ? 1 : slotCount;
        for (int i = 0; i < eagerCount; i++)
            _instances[i] = factory(i) ?? throw new InvalidOperationException($"Factory returned null for slot {i}.");
    }

    /// <summary>
    /// Get the instance for the given worker slot. Same slot always returns
    /// the same reference. Different slots never share an instance.
    /// </summary>
    public T Get(int slotIndex)
    {
        if ((uint)slotIndex >= (uint)_instances.Length)
            throw new ArgumentOutOfRangeException(nameof(slotIndex), $"Slot {slotIndex} out of range [0, {_instances.Length}).");

        return Volatile.Read(ref _instances[slotIndex])
            ?? throw new InvalidOperationException($"Worker slot {slotIndex} has not been initialized.");
    }

    /// <summary>
    /// Get the instance for <paramref name="slotIndex"/> if it has already been
    /// created, or null if it is still deferred.
    /// </summary>
    public T? GetIfCreated(int slotIndex)
    {
        if ((uint)slotIndex >= (uint)_instances.Length)
            throw new ArgumentOutOfRangeException(nameof(slotIndex), $"Slot {slotIndex} out of range [0, {_instances.Length}).");

        return Volatile.Read(ref _instances[slotIndex]);
    }

    /// <summary>
    /// Get the instance for <paramref name="slotIndex"/>, invoking
    /// <paramref name="factory"/> at most once under initialization locking if absent.
    /// </summary>
    public T GetOrCreate(int slotIndex, Func<int, T> factory)
    {
        if ((uint)slotIndex >= (uint)_instances.Length)
            throw new ArgumentOutOfRangeException(nameof(slotIndex), $"Slot {slotIndex} out of range [0, {_instances.Length}).");
        if (factory == null)
            throw new ArgumentNullException(nameof(factory));

        T? existing = Volatile.Read(ref _instances[slotIndex]);
        if (existing != null)
            return existing;

        lock (_initLock)
        {
            existing = Volatile.Read(ref _instances[slotIndex]);
            if (existing != null)
                return existing;

            T created = factory(slotIndex) ?? throw new InvalidOperationException($"Factory returned null for slot {slotIndex}.");
            Volatile.Write(ref _instances[slotIndex], created);
            return created;
        }
    }
}
