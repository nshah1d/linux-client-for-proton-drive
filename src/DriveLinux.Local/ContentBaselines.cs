using System.Collections.Concurrent;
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

/// <summary>Durable storage for content baselines, keyed by local identity.</summary>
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
/// moves the stamp, so the identifier differs from any the engine holds and the engine reads the file again, through an
/// upload read that waits and writes back first.
/// </para>
/// <para>
/// Nothing is held in memory per file beyond what the store holds, so the tracker's state follows the live files and a
/// deletion that forgets a baseline releases everything known about the file.
/// </para>
/// </remarks>
internal sealed class ContentTracker(IContentBaselines store)
{
    public IContentBaselines Store { get; } = store;

    /// <summary>Waits until a status a reading will be compared with is past its stamp, as <see cref="Linux.WaitPastStamp"/> does.</summary>
    internal Action<StatxBuffer> WaitPastStamp { get; set; } = Linux.WaitPastStamp;

    /// <summary>The revision identifier for a file's current state, establishing or checking its baseline.</summary>
    /// <param name="identity">The file's local identity, which its baseline is kept under.</param>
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
        var baseline = Store.Find(identity);

        if (baseline is null)
        {
            Settle(stat, handle);
            Store.Put(identity, new ContentBaseline(size, modified, changed, Sha1: null, Stamp: 0));
            return Compose(size, modified, 0);
        }

        if (baseline.ChangedNanoseconds == changed)
        {
            return Compose(size, modified, baseline.Stamp);
        }

        if (baseline.Size != size || baseline.ModifiedNanoseconds != modified)
        {
            // The size or modification time already carries the change into the identifier; the old digest no longer
            // describes the content.
            Settle(stat, handle);
            Store.Put(identity, new ContentBaseline(size, modified, changed, Sha1: null, baseline.Stamp));
            return Compose(size, modified, baseline.Stamp);
        }

        Settle(stat, handle);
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
    public string Current(long identity, StatxBuffer stat) =>
        Compose((long)stat.Size, Nanoseconds(stat.ModifiedSeconds, stat.ModifiedNanoseconds), Store.Find(identity)?.Stamp ?? 0);

    /// <summary>Records that a file may have been written, whatever its size and modification time now say.</summary>
    public string Advance(long identity, StatxBuffer stat)
    {
        var size = (long)stat.Size;
        var modified = Nanoseconds(stat.ModifiedSeconds, stat.ModifiedNanoseconds);
        var stamp = (Store.Find(identity)?.Stamp ?? 0) + 1;
        Store.Put(identity, new ContentBaseline(size, modified, Nanoseconds(stat.ChangedSeconds, stat.ChangedNanoseconds), Sha1: null, stamp));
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

        Store.Put(identity, new ContentBaseline(
            (long)after.Size,
            Nanoseconds(after.ModifiedSeconds, after.ModifiedNanoseconds),
            Nanoseconds(after.ChangedSeconds, after.ChangedNanoseconds),
            sha1.ToArray(),
            Store.Find(identity)?.Stamp ?? 0));
    }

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
