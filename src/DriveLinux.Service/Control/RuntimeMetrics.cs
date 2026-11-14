using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace DriveLinux.Service.Control;

/// <summary>
/// The process's own resource figures, read without touching synchronisation: its managed heap and what the runtime has
/// committed and allocated, its collections, its threads and its uptime. They measure the service's operating envelope
/// from outside it, beside what /proc shows of the same process.
/// </summary>
/// <remarks>
/// Asked to collect first, it runs two full blocking, compacting collections around the pending finalisers, so the heap
/// it reports is what is still reachable; a figure that keeps rising across such readings is retained state. Each such
/// collection stops every thread of the service while it compacts the heap, and the control socket admits any process of
/// the service's user, so a collecting read runs at most once in <see cref="CollectionInterval"/>; a read asking to
/// collect sooner is answered without collecting and names when the next may.
/// </remarks>
internal sealed class RuntimeMetrics(TimeProvider time)
{
    /// <summary>The shortest time between two collecting reads.</summary>
    public static readonly TimeSpan CollectionInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private DateTimeOffset? _lastCollection;

    public JsonObject Read(bool collect)
    {
        DateTimeOffset? nextCollection = null;
        if (collect)
        {
            lock (_gate)
            {
                var now = time.GetUtcNow();
                if (_lastCollection is { } last && now - last < CollectionInterval)
                {
                    nextCollection = last + CollectionInterval;
                    collect = false;
                }
                else
                {
                    _lastCollection = now;
                }
            }
        }

        if (collect)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        var memory = GC.GetGCMemoryInfo(GCKind.Any);
        using var process = Process.GetCurrentProcess();
        var figures = new JsonObject
        {
            ["collected"] = collect,
            ["managed_heap_bytes"] = GC.GetTotalMemory(forceFullCollection: false),
            ["heap_size_bytes"] = memory.HeapSizeBytes,
            ["fragmented_bytes"] = memory.FragmentedBytes,
            ["committed_bytes"] = memory.TotalCommittedBytes,
            ["total_allocated_bytes"] = GC.GetTotalAllocatedBytes(precise: false),
            ["collections"] = new JsonArray(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)),
            ["pause_time_percentage"] = memory.PauseTimePercentage,
            ["working_set_bytes"] = Environment.WorkingSet,
            ["threads"] = process.Threads.Count,
            ["thread_pool_threads"] = ThreadPool.ThreadCount,
            ["thread_pool_pending"] = ThreadPool.PendingWorkItemCount,
            ["uptime_seconds"] = Math.Round((DateTime.Now - process.StartTime).TotalSeconds, 1),
        };
        if (nextCollection is { } next)
        {
            figures["next_collection_after"] = next.ToString("O", CultureInfo.InvariantCulture);
        }

        return figures;
    }
}
