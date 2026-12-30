using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local;

/// <summary>
/// What is known about one file's content: the size, modification time and status change time it had when its content
/// was last established, the SHA-1 of that content when it was read, and a stamp that advances whenever the content
/// may have changed without its size or modification time showing it.
/// </summary>
/// <remarks>Times are nanoseconds since the Unix epoch.</remarks>
public sealed record ContentBaseline(long Size, long ModifiedNanoseconds, long ChangedNanoseconds, byte[]? Sha1, long Stamp);

/// <summary>Durable storage for content baselines, keyed by a file's own identity, which every name of it shares.</summary>
/// <remarks>
/// Losing a baseline, or a write to one, only ever makes a file look changed, so a store may buffer writes; it must never
/// return a baseline the client did not give it.
/// </remarks>
public interface IContentBaselines
{
    ContentBaseline? Find(long identity);

    void Put(long identity, ContentBaseline baseline);

    void Forget(long identity);
}

/// <summary>Baselines held in memory, for a client whose baselines need not outlive the process.</summary>
public sealed class InMemoryContentBaselines : IContentBaselines
{
    private readonly ConcurrentDictionary<long, ContentBaseline> _baselines = new();

    public ContentBaseline? Find(long identity) => _baselines.TryGetValue(identity, out var baseline) ? baseline : null;

    public void Put(long identity, ContentBaseline baseline) => _baselines[identity] = baseline;

    public void Forget(long identity) => _baselines.TryRemove(identity, out _);

    /// <summary>Gets how many baselines are held, which follows the live files a client has seen.</summary>
    public int Count => _baselines.Count;
}

/// <summary>
/// Turns content baselines into the revision identifier the engine compares, so no content change can hide behind an
/// unchanged size and modification time.
/// </summary>
/// <remarks>
/// <para>
/// When both sides of a comparison carry a revision identifier the engine compares only that, so the identifier joins
/// the size, the modification time and the stamp: any of the three moving reads as a content change.
/// </para>
/// <para>
/// Content met at a size and modification time the baseline does not hold starts its stamp at how far the status change
/// time lies past the modification time, in nanoseconds. An ordinary write moves both together, which gives zero. A
/// modification time set by a program gives the distance, which is greater for every later moment, while a stamp advances
/// by one for each change. So a file put in place of another with its size and modification time, as unpacking a newer
/// archive with fixed times does, starts past the stamp of the one it replaced and never carries the identifier the
/// engine holds for it.
/// </para>
/// <para>
/// A file with several names has one baseline. A change made through one name is found at each of the others when that
/// name is next described. A file whose status change time moved is read when the first of its names is described, and
/// not again for the others while it stays as it was read.
/// </para>
/// <para>
/// No process can set the status change time back, and it moves on a rename or a permission change as well as on a
/// write. A file whose status change time moved while its size and modification time did not is read and its SHA-1
/// compared with the baseline's; only a different digest, or no recorded digest, advances the stamp. It is read every
/// time, whether or not the watcher saw the file written: a write through a memory mapping raises no inotify event, and
/// a writer may set the modification time back. The read costs one pass over a file that was renamed or had its
/// permissions changed, and nothing for a file that did not change.
/// </para>
/// <para>
/// The kernel stamps a write through a mapping when the page becomes writable and not again while the page stays dirty,
/// so a later write to that page moves no time until the page has been written back. Every status <see cref="Observe"/>
/// stores as a baseline, every reading an upload is taken from, and the version a download's commit is checked against,
/// therefore follows a <see cref="Linux.WriteBack"/>: each page is clean at that moment, so a write that lands afterwards
/// moves the status change time, and one that landed before is in the bytes read. The status is read before the
/// write-back; read after it, a write landing between the two would be taken into the baseline with its page left dirty,
/// and the next write to that page would move no time. Where a kernel stamps from a coarse clock, or an inode holds whole
/// seconds, two writes inside one tick read the same, so a status is stored, and a reading taken, only once that status is
/// past its stamp: every later write then reads differently from it. Two stores take neither step. <see cref="Record"/>
/// stores the status read just after the bytes were written or compared, and no read follows it, so waiting would not
/// make a write inside that tick visible. <see cref="Advance"/> stores a status whose pages may still be dirty, but it
/// moves the identifier away from any the engine holds, so the engine reads the file again, through an upload read that
/// waits and writes back first.
/// </para>
/// <para>
/// Nothing is held in memory per file beyond what the store holds. A deletion that forgets a baseline releases everything
/// known about the file, and one that cannot be told from a move leaves the baseline in the store, where it costs a row
/// and never stands for another file. So does the deletion of a name whose file was last described with others.
/// </para>
/// </remarks>
internal sealed class ContentTracker(IContentBaselines store)
{
    public IContentBaselines Store { get; } = store;

    /// <summary>Waits until a status a reading will be compared with is past its stamp, as <see cref="Linux.WaitPastStamp"/> does.</summary>
    internal Action<StatxBuffer> WaitPastStamp { get; set; } = Linux.WaitPastStamp;

    /// <summary>The revision identifier for a file's current state, establishing or checking its baseline.</summary>
    /// <param name="identity">The file's own identity, which its baseline is kept under.</param>
    /// <param name="stat">The file's status as just read through <paramref name="handle"/>.</param>
    /// <param name="handle">
    /// An open handle on the same file, whose dirty pages are written back before any status is stored, and whose content
    /// is read when it has to be compared.
    /// </param>
    public string Observe(long identity, StatxBuffer stat, SafeFileHandle handle)
    {
        var size = (long)stat.Size;
        var modified = Nanoseconds(stat.ModifiedSeconds, stat.ModifiedNanoseconds);
        var changed = Nanoseconds(stat.ChangedSeconds, stat.ChangedNanoseconds);
        var first = changed - modified;
        var baseline = Store.Find(identity);
        if (baseline is { Sha1: null } && baseline.Stamp < first && stat.CreatedUtc > stat.ModifiedUtc)
        {
            // A file born after its own modification time took that time from another. With no digest, and a stamp lower
            // than such a file starts at, as a store from before 1.6 holds, nothing tells it from the file it may have
            // replaced, so it is met anew.
            baseline = null;
        }

        if (baseline?.ChangedNanoseconds == changed)
        {
            return Compose(size, modified, baseline.Stamp);
        }

        Settle(stat, handle);
        if (!Describes(baseline, size, modified))
        {
            // The size, the modification time or the starting stamp carries a change into the identifier, and no digest
            // describes the content yet.
            Store.Put(identity, new ContentBaseline(size, modified, changed, Sha1: null, first));
            return Compose(size, modified, first);
        }

        var digest = DriveLinux.Local.Sha1.Of(handle).ToArray();
        if (Linux.Stat(handle).Version != stat.Version)
        {
            // Written while it was being read: whatever the digest says, the content is moving.
            return Advance(identity, Linux.Stat(handle));
        }

        var stamp = baseline.Sha1 is { } known && known.AsSpan().SequenceEqual(digest) ? baseline.Stamp : baseline.Stamp + 1;
        Store.Put(identity, new ContentBaseline(size, modified, changed, digest, stamp));
        return Compose(size, modified, stamp);
    }

    /// <summary>The revision identifier for a file's current state from its baseline alone, without reading anything.</summary>
    public string Current(long identity, StatxBuffer stat)
    {
        var size = (long)stat.Size;
        var modified = Nanoseconds(stat.ModifiedSeconds, stat.ModifiedNanoseconds);
        return Compose(size, modified, StampOf(Store.Find(identity), size, modified, Nanoseconds(stat.ChangedSeconds, stat.ChangedNanoseconds)));
    }

    /// <summary>Records that a file may have been written, whatever its size and modification time now say.</summary>
    public string Advance(long identity, StatxBuffer stat)
    {
        var size = (long)stat.Size;
        var modified = Nanoseconds(stat.ModifiedSeconds, stat.ModifiedNanoseconds);
        var changed = Nanoseconds(stat.ChangedSeconds, stat.ChangedNanoseconds);
        var baseline = Store.Find(identity);
        var stamp = Describes(baseline, size, modified) ? baseline.Stamp + 1 : changed - modified;
        Store.Put(identity, new ContentBaseline(size, modified, changed, Sha1: null, stamp));
        return Compose(size, modified, stamp);
    }

    /// <summary>
    /// Records the digest of content read from a file, if the file did not change between the two status reads that
    /// bracket the reading.
    /// </summary>
    public void Record(long identity, StatxBuffer before, StatxBuffer after, ReadOnlyMemory<byte> sha1)
    {
        if (before.Version != after.Version)
        {
            return;
        }

        var size = (long)after.Size;
        var modified = Nanoseconds(after.ModifiedSeconds, after.ModifiedNanoseconds);
        var changed = Nanoseconds(after.ChangedSeconds, after.ChangedNanoseconds);
        Store.Put(identity, new ContentBaseline(size, modified, changed, sha1.ToArray(), StampOf(Store.Find(identity), size, modified, changed)));
    }

    /// <summary>Whether a baseline is of this size and modification time.</summary>
    private static bool Describes([NotNullWhen(true)] ContentBaseline? baseline, long size, long modified) =>
        baseline is not null && baseline.Size == size && baseline.ModifiedNanoseconds == modified;

    /// <summary>The stamp of a file's current state: its baseline's while that describes it, and otherwise the one it would be met with.</summary>
    private static long StampOf(ContentBaseline? baseline, long size, long modified, long changed) =>
        Describes(baseline, size, modified) ? baseline.Stamp : changed - modified;

    /// <summary>
    /// Makes a status safe to store as a baseline: once it is past its stamp and the file's pages are written back, no later
    /// write, through a call or a mapping, can leave the file reading as that status.
    /// </summary>
    private void Settle(StatxBuffer stat, SafeFileHandle handle)
    {
        WaitPastStamp(stat);
        Linux.WriteBack(handle);
    }

    private static long Nanoseconds(long seconds, uint nanoseconds) => (seconds * 1_000_000_000) + nanoseconds;

    private static string Compose(long size, long modified, long stamp) =>
        string.Create(CultureInfo.InvariantCulture, $"{size}:{modified}:{stamp}");
}
