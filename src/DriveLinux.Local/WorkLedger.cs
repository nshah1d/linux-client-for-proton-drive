using System.Text.Json;

namespace DriveLinux.Local;

/// <summary>A kind of work the client counts where it crosses one of its own boundaries.</summary>
public enum WorkKind
{
    /// <summary>Files and directories opened.</summary>
    Opens,

    /// <summary>Status reads of files and directories.</summary>
    Stats,

    /// <summary>Directory listings read from the kernel.</summary>
    DirectoryReads,

    /// <summary>Entries those listings returned.</summary>
    EntriesListed,

    /// <summary>Bytes of file content read.</summary>
    BytesRead,

    /// <summary>Bytes of file content written.</summary>
    BytesWritten,

    /// <summary>Bytes passed through SHA-1.</summary>
    BytesHashed,

    /// <summary>Events read from the watcher's kernel queue.</summary>
    WatchEvents,

    /// <summary>Times the watcher found events lost, by an overflow, an unmount or a dropped watch, and asked for the root to be read again whole.</summary>
    WatchLosses,

    /// <summary>Change entries the local and remote event sources delivered to the engine.</summary>
    EventsDelivered,

    /// <summary>Requests made of the remote, through the engine's client and the inspector alike.</summary>
    RemoteRequests,

    /// <summary>Of those, the inspector's reads of nodes by identity, by name or by ancestry, outside the engine's own requests.</summary>
    RemoteInspections,

    /// <summary>Remote folder listings.</summary>
    RemoteListings,

    /// <summary>Entries those listings returned.</summary>
    RemoteEntriesListed,

    /// <summary>Remote changes sent: folder and file creates, revisions, moves and removals.</summary>
    RemoteChanges,

    /// <summary>Bytes of content handed to the uploader.</summary>
    BytesUploaded,

    /// <summary>Microseconds spent waiting on remote requests.</summary>
    RemoteWaitMicroseconds,

    /// <summary>Passes of the engine's detection and synchronisation.</summary>
    EnginePasses,
}

/// <summary>Counts of work, each added to atomically, so the threads of one root's pass can count into it at once.</summary>
public sealed class WorkCounters
{
    private static readonly WorkKind[] Kinds = Enum.GetValues<WorkKind>();
    private readonly long[] _counts = new long[Kinds.Length];

    public void Add(WorkKind kind, long amount = 1) => Interlocked.Add(ref _counts[(int)kind], amount);

    public long this[WorkKind kind] => Interlocked.Read(ref _counts[(int)kind]);

    /// <summary>Every count as it stands, keyed by kind.</summary>
    public IReadOnlyDictionary<WorkKind, long> Snapshot() => Kinds.ToDictionary(kind => kind, kind => this[kind]);

    /// <summary>What was counted between two snapshots of the same counters.</summary>
    public static IReadOnlyDictionary<WorkKind, long> Between(IReadOnlyDictionary<WorkKind, long> before, IReadOnlyDictionary<WorkKind, long> after) =>
        Kinds.ToDictionary(kind => kind, kind => after[kind] - before[kind]);

    /// <summary>Counts keyed by the snake-case name of their kind, as the control socket reports them.</summary>
    public static IReadOnlyDictionary<string, long> Named(IReadOnlyDictionary<WorkKind, long> counts) =>
        counts.ToDictionary(pair => JsonNamingPolicy.SnakeCaseLower.ConvertName(pair.Key.ToString()), pair => pair.Value);
}

/// <summary>
/// Attributes the work counted at the client's boundaries to the root it is done for. The driver attributes everything a
/// root's pass does to that root's counters, and the attribution follows the pass across every await and every task it
/// starts, so a system call made deep inside the engine for that pass is counted for that root.
/// </summary>
/// <remarks>
/// The boundaries are the ones every piece of the engine's work crosses, because the engine itself runs unmodified: the
/// local system calls, content read, written and hashed, the watcher's queue, the event sources, the remote client and
/// inspector, and the engine's passes. Work outside any pass, such as a root's start, is counted for nobody. A count is
/// one atomic addition, so counting never becomes the expensive part of the work it measures.
/// </remarks>
public static class WorkLedger
{
    private static readonly AsyncLocal<WorkCounters?> Attributed = new();

    /// <summary>Gets the counters the current flow's work is attributed to, or null outside any root's pass.</summary>
    public static WorkCounters? Current => Attributed.Value;

    /// <summary>
    /// Attributes the current flow's work to these counters, or to nobody when they are null, until the returned scope is
    /// disposed.
    /// </summary>
    public static Scope Attribute(WorkCounters? counters)
    {
        var previous = Attributed.Value;
        Attributed.Value = counters;
        return new Scope(previous);
    }

    /// <summary>Counts work for the root the current flow is attributed to, if any.</summary>
    public static void Count(WorkKind kind, long amount = 1) => Attributed.Value?.Add(kind, amount);

    /// <summary>Restores the attribution that was in place before <see cref="Attribute"/>.</summary>
    public readonly struct Scope(WorkCounters? previous) : IDisposable
    {
        public void Dispose() => Attributed.Value = previous;
    }
}
