#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;

namespace Vintagestory.GameContent;

/// <summary>
/// In-process CLR EventListener for sampled allocation types (GCAllocationTick, about one event
/// per 100 KB) and Monitor contention durations. GC counts and pauses come from the exact
/// GC.CollectionCount / GC.GetTotalPauseDuration APIs instead: runtime events reach an
/// EventListener in batches on a dispatcher thread, so timing them on arrival is meaningless.
/// </summary>
public sealed class OptimumRuntimeEventListener : EventListener
{
    private const string DotNetRuntimeProviderName = "Microsoft-Windows-DotNETRuntime";
    private const EventKeywords GcKeyword = (EventKeywords)0x1;
    private const EventKeywords ContentionKeyword = (EventKeywords)0x4000;
    private const int MaxTrackedTypes = 2048;

    private sealed class TypeBucket
    {
        public long Bytes;
        public long Ticks;
        public long LohBytes;
        /// <summary>The resolved label, kept once the type-name index has answered for this bucket.</summary>
        public volatile string? Label;
    }

    // A compiler generated type is keyed by name and method table address, so classes that share a name stay
    // apart; every other type is keyed by name alone (address 0).
    private readonly record struct AllocKey(string Name, long TypeId);

    private readonly ConcurrentDictionary<AllocKey, TypeBucket> allocByType = new();
    private int trackedBuckets;
    private readonly OptimumProfilerTypeNames typeNames = new();
    private EventSource? clrSource;
    private int disposed;

    private long sampledAllocBytes;
    private long sohBytes;
    private long lohBytes;
    private long pohBytes;
    private long allocTicks;
    private long contentionCount;
    private long contentionTotalNs;
    private long contentionMaxNs;

    public OptimumRuntimeEventListener()
    {
        typeNames.StartIndexing();
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (Volatile.Read(ref disposed) == 0 && eventSource.Name == DotNetRuntimeProviderName)
        {
            Volatile.Write(ref clrSource, eventSource);
            EnableEvents(eventSource, EventLevel.Verbose, GcKeyword | ContentionKeyword);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }
        string? name = eventData.EventName;
        if (name == null)
        {
            return;
        }
        if (name.StartsWith("GCAllocationTick", StringComparison.Ordinal))
        {
            HandleAllocationTick(eventData);
        }
        else if (name.StartsWith("ContentionStop", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref contentionCount);
            long durNs = ReadInt64(eventData, "DurationNs", 0);
            if (durNs > 0)
            {
                Interlocked.Add(ref contentionTotalNs, durNs);
                UpdateMax(ref contentionMaxNs, durNs);
            }
        }
    }

    public void Reset()
    {
        allocByType.Clear();
        Volatile.Write(ref trackedBuckets, 0);
        Interlocked.Exchange(ref sampledAllocBytes, 0);
        Interlocked.Exchange(ref sohBytes, 0);
        Interlocked.Exchange(ref lohBytes, 0);
        Interlocked.Exchange(ref pohBytes, 0);
        Interlocked.Exchange(ref allocTicks, 0);
        Interlocked.Exchange(ref contentionCount, 0);
        Interlocked.Exchange(ref contentionTotalNs, 0);
        Interlocked.Exchange(ref contentionMaxNs, 0);
    }

    public ProfilerRuntimeSnapshot GetSnapshot(int maxTypes)
    {
        long total = Interlocked.Read(ref sampledAllocBytes);
        var buckets = new List<(string Label, long Bytes, long Ticks, long LohBytes)>(allocByType.Count);
        foreach (KeyValuePair<AllocKey, TypeBucket> kv in allocByType)
        {
            string? label = kv.Value.Label;
            if (label == null && typeNames.TryDescribe(kv.Key.Name, kv.Key.TypeId, out label))
            {
                kv.Value.Label = label;
            }
            buckets.Add((label ?? kv.Key.Name,
                Interlocked.Read(ref kv.Value.Bytes), Interlocked.Read(ref kv.Value.Ticks), Interlocked.Read(ref kv.Value.LohBytes)));
        }
        List<ProfilerAllocTypeEntry> entries = TopRows(buckets, maxTypes, total);

        return new ProfilerRuntimeSnapshot
        {
            SampledAllocBytes = total,
            SohBytes = Interlocked.Read(ref sohBytes),
            LohBytes = Interlocked.Read(ref lohBytes),
            PohBytes = Interlocked.Read(ref pohBytes),
            AllocTicks = Interlocked.Read(ref allocTicks),
            ContentionCount = Interlocked.Read(ref contentionCount),
            ContentionTotalMs = Interlocked.Read(ref contentionTotalNs) / 1_000_000.0,
            ContentionMaxMs = Interlocked.Read(ref contentionMaxNs) / 1_000_000.0,
            TopTypes = entries,
        };
    }

    /// <summary>
    /// The largest rows by bytes. Buckets that carry the same label are one row: several method table
    /// addresses can describe the same thing, for example unindexed types that keep their bare name.
    /// </summary>
    internal static List<ProfilerAllocTypeEntry> TopRows(
        IEnumerable<(string Label, long Bytes, long Ticks, long LohBytes)> buckets, int maxTypes, long total)
    {
        var rows = new Dictionary<string, (long Bytes, long Ticks, long LohBytes)>(StringComparer.Ordinal);
        foreach ((string label, long bytes, long ticks, long lohBytes) in buckets)
        {
            rows.TryGetValue(label, out (long Bytes, long Ticks, long LohBytes) sum);
            rows[label] = (sum.Bytes + bytes, sum.Ticks + ticks, sum.LohBytes + lohBytes);
        }

        return rows
            .OrderByDescending(row => row.Value.Bytes)
            .Take(maxTypes)
            .Select(row => new ProfilerAllocTypeEntry
            {
                TypeName = row.Key,
                Bytes = row.Value.Bytes,
                Ticks = row.Value.Ticks,
                SharePct = total > 0 ? row.Value.Bytes * 100.0 / total : 0.0,
                LohBytes = row.Value.LohBytes,
            })
            .ToList();
    }

    private void HandleAllocationTick(EventWrittenEventArgs ev)
    {
        long amount = ReadInt64(ev, "AllocationAmount64", 0);
        if (amount <= 0)
        {
            amount = ReadInt64(ev, "AllocationAmount", 0);
        }
        if (amount <= 0)
        {
            return;
        }

        // AllocationKind: 0 = small object heap, 1 = large object heap, 2 = pinned object heap.
        long kind = ReadInt64(ev, "AllocationKind", 0);
        Interlocked.Add(ref sampledAllocBytes, amount);
        Interlocked.Increment(ref allocTicks);
        if (kind == 1)
        {
            Interlocked.Add(ref lohBytes, amount);
        }
        else if (kind == 2)
        {
            Interlocked.Add(ref pohBytes, amount);
        }
        else
        {
            Interlocked.Add(ref sohBytes, amount);
        }

        string typeName = ReadString(ev, "TypeName");
        if (typeName.Length == 0)
        {
            typeName = "<unknown>";
        }
        var key = new AllocKey(typeName, OptimumProfilerTypeNames.IsCompilerGenerated(typeName) ? ReadPointer(ev, "TypeID") : 0);
        if (!allocByType.TryGetValue(key, out TypeBucket? bucket))
        {
            // The count is approximate: two threads that miss on the same new key both increment it.
            bool full = Volatile.Read(ref trackedBuckets) >= MaxTrackedTypes;
            bucket = allocByType.GetOrAdd(full ? new AllocKey("<other>", 0) : key, static _ => new TypeBucket());
            if (!full)
            {
                Interlocked.Increment(ref trackedBuckets);
            }
        }
        Interlocked.Add(ref bucket.Bytes, amount);
        Interlocked.Increment(ref bucket.Ticks);
        if (kind == 1)
        {
            Interlocked.Add(ref bucket.LohBytes, amount);
        }
    }

    private static int IndexOfPayload(EventWrittenEventArgs ev, string payloadName)
    {
        if (ev.PayloadNames == null || ev.Payload == null)
        {
            return -1;
        }
        int n = Math.Min(ev.PayloadNames.Count, ev.Payload.Count);
        for (int i = 0; i < n; i++)
        {
            if (ev.PayloadNames[i] == payloadName)
            {
                return i;
            }
        }
        return -1;
    }

    private static long ReadInt64(EventWrittenEventArgs ev, string payloadName, long fallback)
    {
        int i = IndexOfPayload(ev, payloadName);
        return i >= 0 && ev.Payload![i] is IConvertible value ? value.ToInt64(null) : fallback;
    }

    /// <summary>A pointer sized payload as an integer. It is only compared, never dereferenced.</summary>
    private static long ReadPointer(EventWrittenEventArgs ev, string payloadName)
    {
        int i = IndexOfPayload(ev, payloadName);
        return i < 0 ? 0 : ev.Payload![i] switch
        {
            IntPtr pointer => pointer.ToInt64(),
            UIntPtr pointer => unchecked((long)pointer.ToUInt64()),
            ulong value => unchecked((long)value),
            long value => value,
            _ => 0,
        };
    }

    private static string ReadString(EventWrittenEventArgs ev, string payloadName)
    {
        int i = IndexOfPayload(ev, payloadName);
        return i >= 0 ? ev.Payload![i]?.ToString() ?? "" : "";
    }

    private static void UpdateMax(ref long target, long candidate)
    {
        long cur = Volatile.Read(ref target);
        while (candidate > cur)
        {
            long prev = Interlocked.CompareExchange(ref target, candidate, cur);
            if (prev == cur)
            {
                break;
            }
            cur = prev;
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }
        typeNames.Release();
        EventSource? source = Interlocked.Exchange(ref clrSource, null);
        if (source != null)
        {
            DisableEvents(source);
        }
        base.Dispose();
    }
}
