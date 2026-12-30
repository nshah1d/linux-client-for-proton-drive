using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Local;

/// <summary>Why an object was moved into the recovery area.</summary>
public enum RecoveryReason
{
    /// <summary>The engine deleted the object locally, following a remote deletion or move out of the root.</summary>
    EngineDeletion,

    /// <summary>The object held bytes found nowhere else when a confirmed web deletion reached it.</summary>
    UniqueBytesBeforeWebDeletion,
}

/// <summary>
/// What a recovery entry's manifest records about the object it holds. A directory's size is the total size of the
/// files beneath it.
/// </summary>
public sealed record RecoveryManifest(
    string OriginalPath,
    long Identity,
    bool IsDirectory,
    long Size,
    DateTime LastWriteTimeUtc,
    DateTime RecoveredAtUtc,
    RecoveryReason Reason);

/// <summary>
/// A hidden directory at the top of a root that receives local objects instead of deleting them. Moving within one file
/// system is a rename, so a directory of any size is preserved in one step and nothing is copied.
/// </summary>
/// <remarks>
/// <para>
/// The local client never reports the directory and refuses its name for anything created at the root, so nothing in it
/// is synchronised. Each entry is a directory holding only the object, under its original name, with the entry's manifest
/// beside the directory as <c>&lt;entry&gt;.manifest.json</c>, so the area stays readable without the service's journal
/// and no original name, <c>manifest.json</c> included, can meet the manifest. Entries written with the manifest inside
/// the directory are still read; one whose manifest names an object called <c>manifest.json</c> holds no object, since its
/// preservation could never have moved one in, and reads as no entry.
/// </para>
/// <para>
/// Everything done to the area happens beneath the verified root's handle, without following a link or crossing a
/// mount: listing it, reading a manifest, emptying an entry and discarding one. A link placed anywhere in the area,
/// even in place of the area itself, is never followed, so nothing outside the root can be read, listed or removed
/// through it; a discard removes a link inside an entry as the link.
/// </para>
/// </remarks>
public sealed class RecoveryArea
{
    /// <summary>The directory name at the root.</summary>
    public const string FolderName = ".ProtonDriveLinux";

    internal const string EntriesFolderName = "Recovery";
    internal const string ManifestName = "manifest.json";

    /// <summary>The suffix that names an entry's manifest beside the entry's directory.</summary>
    internal const string ManifestSuffix = ".manifest.json";

    /// <summary>The prefix an entry's directory carries while a reclaim removes its files, which no entry name can begin with.</summary>
    internal const string ReclaimingPrefix = ".reclaiming.";

    /// <summary>The most bytes a manifest is read up to; one written by the area is a few hundred bytes.</summary>
    private const int MaxManifestBytes = 64 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions ManifestFormat = new() { WriteIndented = true };

    private readonly TimeProvider _time;

    public RecoveryArea(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>
    /// Gets or sets the most bytes the area may hold, or null for no bound. Reaching it refuses further moves into the
    /// area; nothing already in it is ever removed to make room.
    /// </summary>
    public long? BudgetBytes { get; set; }

    /// <summary>
    /// The bytes the area holds, summed from its readable entries. Each manifest is read through the same bounded reader as
    /// every other read of the area, so a manifest of any size costs at most its bound, and a size below zero counts as
    /// nothing, so a manifest placed in the area by anything but the client can only fill the budget, never make room in
    /// it. A kept object counts at the larger of its manifest's size and the bytes it holds now, a directory's being the
    /// regular files of its tree as <see cref="TreeBytes"/> reads them, because a writer that still held the object, or a
    /// file beneath it, when it was moved in can go on growing it, and anything can write through the area's own path. An
    /// entry without a readable manifest counts as nothing and is never removed.
    /// </summary>
    internal static long UsedBytes(SafeFileHandle root)
    {
        using var entries = OpenEntries(root);
        if (entries is null)
        {
            return 0;
        }

        long used = 0;
        foreach (var name in Linux.ReadDirectory(entries))
        {
            if (Read(entries, Encoding.UTF8.GetString(name), measureTree: true, out var keptBytes) is { } entry)
            {
                var size = Math.Max(Math.Max(entry.Manifest.Size, 0), keptBytes);
                used = size > long.MaxValue - used ? long.MaxValue : used + size;
            }
        }

        return used;
    }

    /// <summary>
    /// How long a whole measure of the area stands for admissions. Within it each preservation adds its own size, kept
    /// files a writer may still hold are measured again at every admission, up to <see cref="MostWatchedKeptFiles"/> of
    /// them, and a change to the entries directory this area did not make measures the whole area again wherever the
    /// directory shows it, as <see cref="PreserveWithinBudget"/> sets out. Whatever else changes the area's bytes, growth
    /// through the area's own path or beneath a kept directory among it, is counted at the next whole measure, as far as
    /// <see cref="TreeBytes"/> can read a kept directory.
    /// </summary>
    internal static readonly TimeSpan MeasureLifetime = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The most kept files measured again at every admission because a writer may still hold them. A file beyond it is
    /// counted at each whole measure, as growth through the area's own path is, so a deletion of many such files stays
    /// linear in their number.
    /// </summary>
    internal const int MostWatchedKeptFiles = 1024;

    private readonly object _ledgerGate = new();
    private Ledger? _ledger;

    /// <summary>
    /// Moves the entry <paramref name="name"/> of <paramref name="parent"/> into a new recovery entry, as
    /// <see cref="Preserve(SafeFileHandle, SafeFileHandle, string, RecoveryManifest)"/> does, once the budget has room for
    /// the manifest's size, and returns the entry's path relative to the root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Room is judged and the object moved under one lock, so two preservations into one area never both take the last
    /// of it. The comparison is made against the room left, so a total held at the largest size refuses rather than
    /// wrapping past it.
    /// </para>
    /// <para>
    /// The total comes from a ledger: a whole measure, as <see cref="UsedBytes"/> reads it, stands for
    /// <see cref="MeasureLifetime"/> while each preservation adds its own size, so a deletion of many objects reads the
    /// whole area about once a minute rather than once for every object.
    /// </para>
    /// <para>
    /// The entries directory is stated at every admission. An entry added or removed by anything but this area's own
    /// preservations changes the directory's link count where the file system keeps one, and any change to the directory
    /// changes its times, so either measures the area whole again, as does a clock that cannot say how long the measure
    /// has stood. A change the link count cannot show, made within the same tick of the file system's clock as the
    /// directory was last stated, or while one of this area's own preservations ran, waits for the next whole measure,
    /// at most <see cref="MeasureLifetime"/> away.
    /// </para>
    /// </remarks>
    /// <exception cref="FileSystemClientException{T}">The budget has no room, with FreeSpaceExceeded; nothing moves.</exception>
    internal string PreserveWithinBudget(SafeFileHandle root, SafeFileHandle parent, string name, RecoveryManifest manifest, long objectId)
    {
        lock (_ledgerGate)
        {
            if (BudgetBytes is not { } budget)
            {
                _ledger = null;
                return Preserve(root, parent, name, manifest);
            }

            var asked = Math.Max(manifest.Size, 0);
            var ledger = Current(root);
            if (asked > budget || ledger.Held > budget - asked)
            {
                throw new FileSystemClientException<long>(
                    $"Kept copies have reached the {budget}-byte limit. Files waiting to be kept haven't been moved or deleted. Export copies you need, then choose copies to discard to make room",
                    FileSystemErrorCode.FreeSpaceExceeded,
                    objectId);
            }

            var path = Preserve(root, parent, name, manifest, out var entryName);
            Record(root, ledger, entryName, name, asked);
            return path;
        }
    }

    /// <summary>
    /// Moves the entry <paramref name="name"/> of <paramref name="parent"/> into a new recovery entry under
    /// <paramref name="root"/> and returns the entry's path relative to the root.
    /// </summary>
    /// <remarks>
    /// The manifest reaches storage before the object moves, so an interruption leaves either the object in place with a
    /// spare manifest or the object recovered with its manifest, never an unexplained object. A preservation that moves
    /// nothing removes what it wrote, so it leaves no entry behind.
    /// </remarks>
    private static string Preserve(SafeFileHandle root, SafeFileHandle parent, string name, RecoveryManifest manifest) =>
        Preserve(root, parent, name, manifest, out _);

    private static string Preserve(SafeFileHandle root, SafeFileHandle parent, string name, RecoveryManifest manifest, out string entryName)
    {
        using var entries = OpenOrCreate(OpenOrCreate(root, FolderName, owned: false), EntriesFolderName, owned: true);
        var stamp = manifest.RecoveredAtUtc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        while (true)
        {
            entryName = $"{stamp}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
            try
            {
                Linux.MakeDirectory(entries, entryName, 0x1C0);
                break;
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
            {
                // A second entry in the same second drew the same suffix; another draw is taken.
            }
        }

        using var entry = Linux.OpenAt(entries, entryName, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
        try
        {
            WriteManifest(entries, entryName + ManifestSuffix, manifest);
            Linux.Rename(parent, name, entry, name, Linux.RenameNoReplace);
        }
        catch (Exception exception) when (exception is LinuxCallException or IOException)
        {
            Abandon(entries, entryName);
            throw;
        }

        Linux.Sync(entry);
        Linux.Sync(parent);
        return $"{FolderName}/{EntriesFolderName}/{entryName}/{name}";
    }

    /// <summary>
    /// Removes what a preservation that moved nothing left behind: the empty entry, then its manifest. The manifest goes
    /// only once the entry is gone, so a manifest is never removed from beside an object. Each removal is attempted on its
    /// own and a failure leaves it standing, because the failure that stopped the preservation is the one to report, and
    /// a manifest beside an entry holding no object reads as no entry.
    /// </summary>
    private static void Abandon(SafeFileHandle entries, string entryName)
    {
        try
        {
            Linux.Unlink(entries, entryName, directory: true);
        }
        catch (LinuxCallException exception) when (exception.Errno != Linux.ENOENT)
        {
            return;
        }

        try
        {
            Linux.Unlink(entries, entryName + ManifestSuffix, directory: false);
            Linux.Sync(entries);
        }
        catch (LinuxCallException)
        {
            // Left standing: a manifest beside no entry reads as nothing.
        }
    }

    /// <summary>
    /// The ledger for this admission: the standing one with its watched kept files measured again, or a whole measure when
    /// there is none, it has stood its lifetime, or the entries directory has changed since it was taken. The directory is
    /// stated before the whole measure, so a change made while it reads shows at the next admission.
    /// </summary>
    private Ledger Current(SafeFileHandle root)
    {
        var stamp = StampOf(root);
        if (_ledger is { } standing && standing.Stamp == stamp
            && _time.GetElapsedTime(standing.MeasuredAt) is var age && age >= TimeSpan.Zero && age < MeasureLifetime)
        {
            MeasureWatched(root, standing, adjustHeld: true);
            return standing;
        }

        var measured = new Ledger(UsedBytes(root), _time.GetTimestamp(), stamp);
        if (_ledger is { } earlier)
        {
            foreach (var (entryName, kept) in earlier.Watched)
            {
                measured.Watched[entryName] = kept;
            }

            // The whole measure has counted each watched file as it stands, so only what each counts for is brought level.
            MeasureWatched(root, measured, adjustHeld: false);
        }

        _ledger = measured;
        return measured;
    }

    /// <summary>
    /// Counts a preservation just made: its manifest's size, and what its kept file holds beyond that if it grew before
    /// it moved. A kept file a writer may still hold is watched while there is room. The entries directory's new state
    /// becomes the ledger's when the preservation's own entry is the only one it gained, or the only one in an area it
    /// created, read from the directory's link count where the file system keeps one, which counts each entry's directory
    /// beside the directory's own two links; otherwise the next admission measures the area whole.
    /// </summary>
    private void Record(SafeFileHandle root, Ledger ledger, string entryName, string name, long asked)
    {
        ledger.Held = Sum(ledger.Held, asked);
        try
        {
            var before = ledger.Stamp;
            var after = StampOf(root);
            var ownChangeOnly = after is { } now && (before is { } was
                ? now.Device == was.Device && now.Inode == was.Inode && (was.Links < 2 || now.Links < 2 || now.Links == was.Links + 1)
                : now.Links < 2 || now.Links == 3);
            if (!ownChangeOnly)
            {
                _ledger = null;
                return;
            }

            ledger.Stamp = after;
            using var entries = OpenEntries(root) ?? throw new LinuxCallException("openat2", Linux.ENOENT);
            using var entry = Linux.OpenAt(entries, entryName, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
            var nameBytes = Encoding.UTF8.GetBytes(name);
            var stated = Linux.StatEntry(entry, nameBytes);
            if (!stated.IsRegularFile)
            {
                return;
            }

            var counted = Math.Max(asked, (long)Math.Min(stated.Size, long.MaxValue));
            ledger.Held = Sum(ledger.Held, counted - asked);
            if (WriterMayHold(entry, nameBytes, stated) && ledger.Watched.Count < MostWatchedKeptFiles)
            {
                ledger.Watched[entryName] = new WatchedKeptFile(name, asked) { Counted = counted };
            }
        }
        catch (LinuxCallException)
        {
            _ledger = null;
        }
    }

    /// <summary>
    /// Measures each watched kept file again, at the larger of its manifest's size and what it holds now, and stops
    /// watching one no writer holds any longer. One whose object has left its entry counts as nothing.
    /// </summary>
    /// <param name="root">The verified root's handle, through which each kept file is opened.</param>
    /// <param name="ledger">The area's ledger, whose watched files are measured.</param>
    /// <param name="adjustHeld">Whether the ledger's total takes the change, or has already counted the files as they stand.</param>
    private static void MeasureWatched(SafeFileHandle root, Ledger ledger, bool adjustHeld)
    {
        if (ledger.Watched.Count == 0)
        {
            return;
        }

        using var entries = OpenEntries(root);
        foreach (var (entryName, kept) in ledger.Watched.ToArray())
        {
            long now = 0;
            var mayHold = false;
            if (entries is not null)
            {
                try
                {
                    using var entry = Linux.OpenAt(entries, entryName, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
                    var nameBytes = Encoding.UTF8.GetBytes(kept.Name);
                    var stated = Linux.StatEntry(entry, nameBytes);
                    if (stated.IsRegularFile)
                    {
                        now = Math.Max(kept.ManifestSize, (long)Math.Min(stated.Size, long.MaxValue));
                        mayHold = WriterMayHold(entry, nameBytes, stated);
                    }
                }
                catch (LinuxCallException)
                {
                    // The entry or its object is gone, so it holds nothing for the area to count.
                }
            }

            if (adjustHeld)
            {
                ledger.Held = Sum(ledger.Held, now - kept.Counted);
            }

            kept.Counted = now;
            if (!mayHold)
            {
                ledger.Watched.Remove(entryName);
            }
        }
    }

    /// <summary>
    /// Whether a writer may still hold a kept file. It is false only when the kernel grants a read lease, which it does
    /// only while no descriptor has the file open for writing (https://man7.org/linux/man-pages/man2/F_GETLEASE.2const.html);
    /// a file the lease cannot answer for, as one another user owns, or one replaced while it was opened, may be held.
    /// </summary>
    private static bool WriterMayHold(SafeFileHandle entry, byte[] name, StatxBuffer stated)
    {
        try
        {
            using var file = Linux.OpenEntry(entry, name, Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined);
            if (Linux.Stat(file).Inode != stated.Inode || !Linux.TryReadLease(file))
            {
                return true;
            }

            Linux.ReleaseLease(file);
            return false;
        }
        catch (LinuxCallException)
        {
            return true;
        }
    }

    /// <summary>The state of the entries directory, or null when the root holds no area; an entry added, removed or renamed changes it.</summary>
    private static EntriesStamp? StampOf(SafeFileHandle root)
    {
        using var entries = OpenEntries(root);
        if (entries is null)
        {
            return null;
        }

        var stat = Linux.Stat(entries);
        return new EntriesStamp(stat.Device, stat.Inode, stat.LinkCount, stat.ChangedSeconds, stat.ChangedNanoseconds, stat.ModifiedSeconds, stat.ModifiedNanoseconds);
    }

    /// <summary>Adds a change to a total kept between zero and the largest size; a total at the largest size stays there.</summary>
    private static long Sum(long total, long change) =>
        total == long.MaxValue ? total
        : change > 0 && total > long.MaxValue - change ? long.MaxValue
        : Math.Max(total + change, 0);

    /// <summary>The entries directory as a ledger last saw it: its identity, link count and change and modification times.</summary>
    private readonly record struct EntriesStamp(ulong Device, ulong Inode, uint Links, long ChangedSeconds, uint ChangedNanoseconds, long ModifiedSeconds, uint ModifiedNanoseconds);

    /// <summary>The area's bytes as last measured whole, with each preservation since added, and the kept files watched for growth.</summary>
    private sealed class Ledger(long held, long measuredAt, EntriesStamp? stamp)
    {
        public long Held { get; set; } = held;

        /// <summary>Gets the clock's timestamp when the whole measure was taken.</summary>
        public long MeasuredAt { get; } = measuredAt;

        public EntriesStamp? Stamp { get; set; } = stamp;

        public Dictionary<string, WatchedKeptFile> Watched { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>A kept file a writer may still hold, by its entry, with the bytes the ledger counts for it.</summary>
    private sealed class WatchedKeptFile(string name, long manifestSize)
    {
        public string Name { get; } = name;

        public long ManifestSize { get; } = manifestSize;

        public long Counted { get; set; }
    }

    internal DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>Every readable entry of the area beneath a verified root, ordered by name, which begins with its time.</summary>
    internal static IReadOnlyList<RecoveryEntry> Entries(SafeFileHandle root)
    {
        using var entries = OpenEntries(root);
        if (entries is null)
        {
            return [];
        }

        var found = new List<RecoveryEntry>();
        foreach (var name in Linux.ReadDirectory(entries))
        {
            if (Decode(name) is { } id && Read(entries, id) is { } entry)
            {
                found.Add(entry);
            }
        }

        return [.. found.OrderBy(entry => entry.Id, StringComparer.Ordinal)];
    }

    /// <summary>The readable entry with an identity beneath a verified root, or null when there is none.</summary>
    internal static RecoveryEntry? Find(SafeFileHandle root, string id)
    {
        using var entries = OpenEntries(root);
        return entries is null ? null : Read(entries, id);
    }

    /// <summary>
    /// Removes an entry and everything in it beneath a verified root, never following a link: a link inside the entry is
    /// removed as the link, and a mount inside it stops the removal with an error. An object nesting deeper than
    /// <see cref="MaxWalkDepth"/> directories, counted from the object as every walk counts, is refused before anything
    /// is removed.
    /// </summary>
    /// <exception cref="LinuxCallException">The entry or something in it cannot be removed.</exception>
    /// <exception cref="RecoveryActionException">The entry nests too deep to be removed.</exception>
    internal static void Discard(SafeFileHandle root, string id)
    {
        using var entries = OpenEntries(root) ?? throw new LinuxCallException("openat2", Linux.ENOENT);
        var name = Encoding.UTF8.GetBytes(id);
        using (var entry = Linux.OpenEntry(entries, name, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined))
        {
            if (NestsDeeperThan(entry, MaxWalkDepth))
            {
                throw TooDeep();
            }
        }

        // The entry's own directory is level zero, so the object beneath it is counted from one.
        RemoveTree(entries, name, depth: 0);
        RemoveManifestBeside(entries, id);
        Linux.Sync(entries);
    }

    /// <summary>The refusal of an action on an entry that nests deeper than any walk descends; the entry is left as it stands.</summary>
    internal static RecoveryActionException TooDeep() =>
        new("too_deep", $"This kept folder is nested more than {MaxWalkDepth} folders deep. It was kept unchanged");

    /// <summary>Removes the manifest and the directory of an entry whose object has been moved out of it.</summary>
    /// <exception cref="LinuxCallException">The entry still holds something else, or cannot be removed.</exception>
    internal static void RemoveEmptied(SafeFileHandle root, string id)
    {
        using var entries = OpenEntries(root) ?? throw new LinuxCallException("openat2", Linux.ENOENT);
        using (var entry = Linux.OpenAt(entries, id, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined))
        {
            try
            {
                Linux.Unlink(entry, ManifestName, directory: false);
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
            {
                // An entry written with its manifest beside the directory holds nothing but its object.
            }
        }

        Linux.Unlink(entries, id, directory: true);
        RemoveManifestBeside(entries, id);
        Linux.Sync(entries);
    }

    /// <summary>
    /// Removes for good the files of an entry that are each exactly a file a copy was proved for: the same identity, size
    /// and SHA-1, with no other descriptor in any process holding it open at the moment it is removed. Anything else
    /// stops the removal and leaves the entry as it stands, with whatever was already proved and removed gone from it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The entry's directory is first renamed to a name no listing reads, so no listing shows the entry and no path that
    /// named it reaches its files while they are checked. Each file is then opened beneath the area's handle and given a
    /// write lease, which the kernel
    /// grants only while no other descriptor has the file open and which makes any later open wait; under the lease its
    /// identity, size and digest are read again and compared with the proof, the lease is checked still unbroken, and only
    /// then is the file unlinked. A writer that kept the file open since before the proof therefore stops the reclaim, and
    /// so does any change to the bytes, however late. A link or special file, which Proton cannot hold, is never proved and
    /// stops the reclaim too. Directories are removed only once empty, so nothing that appeared in them is removed.
    /// </para>
    /// <para>
    /// The one window left is an open that begins in the instant between the last lease check and the unlink, through the
    /// renamed directory no listing shows: it waits for the lease and then reaches an unlinked file.
    /// </para>
    /// </remarks>
    /// <param name="root">The verified root's handle, through which the entry is reached.</param>
    /// <param name="id">The entry's identifier in the recovery area.</param>
    /// <param name="objectName">The name of the entry's object inside its directory.</param>
    /// <param name="proved">The proved state of every file the reclaim may remove, by identity.</param>
    /// <returns>The identities of the files removed, and why the reclaim stopped, or null when it removed the whole entry.</returns>
    internal static (IReadOnlyList<long> Removed, RecoveryActionException? Stopped) Reclaim(
        SafeFileHandle root, string id, string objectName, IReadOnlyDictionary<long, LocalFileState> proved)
    {
        using var entries = OpenEntries(root) ?? throw new LinuxCallException("openat2", Linux.ENOENT);
        var holding = ReclaimingPrefix + id;
        Linux.Rename(entries, id, entries, holding, Linux.RenameNoReplace);
        var removed = new List<long>();
        RecoveryActionException? stopped = null;
        try
        {
            using var directory = Linux.OpenAt(entries, holding, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
            stopped = RemoveProved(directory, Encoding.UTF8.GetBytes(objectName), proved, removed);
            if (stopped is null)
            {
                try
                {
                    Linux.Unlink(directory, ManifestName, directory: false);
                }
                catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
                {
                    // An entry written with its manifest beside the directory holds nothing but its object.
                }
            }
        }
        catch (Exception exception) when (exception is LinuxCallException or IOException)
        {
            stopped = new RecoveryActionException("reclaim_failed", $"Couldn't check or empty this kept copy ({exception.Message}). The remaining contents were kept");
        }

        if (stopped is null)
        {
            try
            {
                Linux.Unlink(entries, holding, directory: true);
                RemoveManifestBeside(entries, id);
                Linux.Sync(entries);
                return (removed, null);
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.ENOTEMPTY)
            {
                stopped = new RecoveryActionException("changed_since_proof", "New contents appeared while this kept copy was being removed. The remaining contents were kept");
            }
        }

        Linux.Rename(entries, holding, entries, id, Linux.RenameNoReplace);
        Linux.Sync(entries);
        return (removed, stopped);
    }

    /// <summary>
    /// Puts back under its own name every entry whose reclaim was interrupted, so its files read as an entry again.
    /// </summary>
    internal static void RestoreInterruptedReclaims(SafeFileHandle root)
    {
        using var entries = OpenEntries(root);
        if (entries is null)
        {
            return;
        }

        foreach (var nameBytes in Linux.ReadDirectory(entries))
        {
            if (Decode(nameBytes) is { } name && name.StartsWith(ReclaimingPrefix, StringComparison.Ordinal) && name.Length > ReclaimingPrefix.Length)
            {
                try
                {
                    Linux.Rename(entries, name, entries, name[ReclaimingPrefix.Length..], Linux.RenameNoReplace);
                }
                catch (LinuxCallException)
                {
                    // An entry of the same name exists, or the name moved since it was listed; it is left for a later read.
                }
            }
        }
    }

    /// <summary>
    /// Removes one directory entry under the reclaim's rules: a first walk proves that everything beneath it is a file the
    /// proof covers, so an entry holding anything else is refused before a byte is removed, and a second walk removes each
    /// file under its lease. Returns why it stopped, or null when everything beneath it was removed.
    /// </summary>
    private static RecoveryActionException? RemoveProved(SafeFileHandle parent, byte[] name, IReadOnlyDictionary<long, LocalFileState> proved, List<long> removed) =>
        Walk(parent, name, remove: false, (directory, child) => CheckProved(directory, child, proved))
        ?? Walk(parent, name, remove: true, (directory, child) => RemoveProvedFile(directory, child, proved, removed));

    /// <summary>Whether a kept file is one the proof covers, by the identity it has now.</summary>
    private static RecoveryActionException? CheckProved(SafeFileHandle directory, byte[] name, IReadOnlyDictionary<long, LocalFileState> proved)
    {
        using var file = Linux.OpenEntry(directory, name, Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined);
        var stat = Linux.Stat(file);
        return stat.IsRegularFile && ConfinedRoot.TryIdentity(file, stat, out var identity) && proved.ContainsKey(identity)
            ? null
            : new RecoveryActionException("not_proved", "Couldn't confirm that every kept file has a matching copy in Proton Drive Trash");
    }

    /// <summary>
    /// Walks one directory entry with an explicit stack of handles, at most <see cref="MaxWalkDepth"/> deep, handing each
    /// regular file to <paramref name="onFile"/> and stopping at the first answer it gives, or at a symbolic link or special file.
    /// With <paramref name="remove"/>, each directory is removed once walked, which fails if anything is left in it.
    /// </summary>
    private static RecoveryActionException? Walk(SafeFileHandle parent, byte[] name, bool remove, Func<SafeFileHandle, byte[], RecoveryActionException?> onFile)
    {
        var stat = Linux.StatEntry(parent, name);
        if (stat.IsRegularFile)
        {
            return onFile(parent, name);
        }

        if (!stat.IsDirectory)
        {
            return new RecoveryActionException("not_proved", "This kept copy contains a symbolic link or special file that Proton Drive can't store. A matching copy couldn't be confirmed");
        }

        var stack = new Stack<(SafeFileHandle Directory, Queue<byte[]> Children, SafeFileHandle Parent, byte[] Name)>();
        try
        {
            var top = Linux.OpenEntry(parent, name, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
            stack.Push((top, new Queue<byte[]>(Linux.ReadDirectory(top)), parent, name));
            while (stack.TryPeek(out var frame))
            {
                if (!frame.Children.TryDequeue(out var child))
                {
                    stack.Pop();
                    frame.Directory.Dispose();
                    try
                    {
                        if (remove)
                        {
                            Linux.UnlinkEntry(frame.Parent, frame.Name, directory: true);
                        }
                    }
                    catch (LinuxCallException exception) when (exception.Errno == Linux.ENOTEMPTY)
                    {
                        return new RecoveryActionException("changed_since_proof", "New contents appeared while this kept copy was being removed");
                    }

                    continue;
                }

                StatxBuffer entry;
                try
                {
                    entry = Linux.StatEntry(frame.Directory, child);
                }
                catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
                {
                    continue;
                }

                if (entry.IsRegularFile)
                {
                    if (onFile(frame.Directory, child) is { } refused)
                    {
                        return refused;
                    }
                }
                else if (entry.IsDirectory)
                {
                    if (stack.Count >= MaxWalkDepth)
                    {
                        return TooDeep();
                    }

                    var opened = Linux.OpenEntry(frame.Directory, child, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
                    stack.Push((opened, new Queue<byte[]>(Linux.ReadDirectory(opened)), frame.Directory, child));
                }
                else
                {
                    return new RecoveryActionException("not_proved", "This kept copy contains a symbolic link or special file that Proton Drive can't store. A matching copy couldn't be confirmed");
                }
            }

            return null;
        }
        finally
        {
            while (stack.TryPop(out var frame))
            {
                frame.Directory.Dispose();
            }
        }
    }

    /// <summary>Removes one kept file under a write lease when it is exactly a proved file; returns why not otherwise.</summary>
    private static RecoveryActionException? RemoveProvedFile(SafeFileHandle directory, byte[] name, IReadOnlyDictionary<long, LocalFileState> proved, List<long> removed)
    {
        using var file = Linux.OpenEntry(directory, name, Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined);
        if (!Linux.TryWriteLease(file))
        {
            return new RecoveryActionException("in_use", "A kept file is open in another app. Close it before trying to free this space again");
        }

        try
        {
            var stat = Linux.Stat(file);
            if (!stat.IsRegularFile || !ConfinedRoot.TryIdentity(file, stat, out var identity) || !proved.TryGetValue(identity, out var expected))
            {
                return new RecoveryActionException("not_proved", "Couldn't confirm that every kept file has a matching copy in Proton Drive Trash");
            }

            if ((long)stat.Size != expected.Size || !Sha1.Of(file).Span.SequenceEqual(expected.Sha1.Span))
            {
                return new RecoveryActionException("changed_since_proof", $"{expected.RelativePath} changed after its copy was checked in Trash. It was kept");
            }

            if (!Linux.HoldsWriteLease(file))
            {
                return new RecoveryActionException("in_use", "A kept file was opened while it was being checked. Close it before trying to free this space again");
            }

            Linux.UnlinkEntry(directory, name, directory: false);
            removed.Add(identity);
            return null;
        }
        finally
        {
            Linux.ReleaseLease(file);
        }
    }

    /// <summary>
    /// The deepest any walk of a tree in a root or in its recovery area descends, counting the directory it starts from,
    /// matching the deepest ancestry the client reads from Proton. Each level a walk enters holds a descriptor until it
    /// returns, and every root shares the service's limit of 4,096, so the bound caps what one walk of a deep tree can
    /// take from the descriptors every other root needs.
    /// </summary>
    internal const int MaxWalkDepth = 512;

    /// <summary>
    /// Whether an opened directory holds a chain of more than <paramref name="levels"/> directories beneath it, read
    /// through handles only, so a walk that would be refused part way can be refused before it changes anything.
    /// </summary>
    internal static bool NestsDeeperThan(SafeFileHandle directory, int levels)
    {
        foreach (var child in Linux.ReadDirectory(directory))
        {
            StatxBuffer stat;
            try
            {
                stat = Linux.StatEntry(directory, child);
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
            {
                continue;
            }

            if (!stat.IsDirectory)
            {
                continue;
            }

            if (levels == 0)
            {
                return true;
            }

            using var inner = Linux.OpenEntry(directory, child, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
            if (NestsDeeperThan(inner, levels - 1))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Removes an entry's manifest beside its directory, if it has one there.</summary>
    private static void RemoveManifestBeside(SafeFileHandle entries, string id)
    {
        try
        {
            Linux.Unlink(entries, id + ManifestSuffix, directory: false);
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
        {
            // An entry written with its manifest inside its directory had it removed with the directory.
        }
    }

    /// <summary>
    /// Opens the area's entries directory beneath a verified root, or returns null when the root holds no area: nothing
    /// at its name, or a link or a file in place of either directory, which is never read as the area.
    /// </summary>
    private static SafeFileHandle? OpenEntries(SafeFileHandle root)
    {
        try
        {
            return Linux.OpenAt(root, $"{FolderName}/{EntriesFolderName}", Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
        }
        catch (LinuxCallException exception) when (exception.Errno is Linux.ENOENT or Linux.ELOOP or Linux.ENOTDIR)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads one entry: its manifest, which must be a regular file of bounded size, and the object it names, which must
    /// be a regular file or a directory directly inside the entry. Anything else reads as no entry.
    /// </summary>
    private static RecoveryEntry? Read(SafeFileHandle entries, string id) => Read(entries, id, measureTree: false, out _);

    /// <summary>
    /// As <see cref="Read(SafeFileHandle, string)"/>, also giving the bytes the kept object holds now: a file's size, and a
    /// directory's tree as <see cref="TreeBytes"/> reads it when <paramref name="measureTree"/> asks for it, otherwise 0.
    /// </summary>
    private static RecoveryEntry? Read(SafeFileHandle entries, string id, bool measureTree, out long keptBytes)
    {
        keptBytes = 0;
        if (!ConfinedRoot.IsValidName(id) || id.EndsWith(ManifestSuffix, StringComparison.Ordinal) || id.StartsWith(ReclaimingPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var entry = Linux.OpenAt(entries, id, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
            RecoveryManifest? manifest;
            SafeFileHandle opened;
            var inside = false;
            try
            {
                opened = Linux.OpenAt(entries, id + ManifestSuffix, Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined);
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
            {
                opened = Linux.OpenAt(entry, ManifestName, Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined);
                inside = true;
            }

            using (var file = opened)
            {
                var stat = Linux.Stat(file);
                if (!stat.IsRegularFile || stat.Size > MaxManifestBytes)
                {
                    return null;
                }

                var bytes = new byte[stat.Size];
                var read = 0;
                while (read < bytes.Length && RandomAccess.Read(file, bytes.AsSpan(read), read) is var count and > 0)
                {
                    read += count;
                }

                manifest = JsonSerializer.Deserialize<RecoveryManifest>(bytes.AsSpan(0, read));
            }

            var name = manifest?.OriginalPath is { } original ? Path.GetFileName(original) : string.Empty;
            if (manifest is null || !ConfinedRoot.IsValidName(name) || (inside && name == ManifestName))
            {
                return null;
            }

            var keptName = Encoding.UTF8.GetBytes(name);
            var kept = Linux.StatEntry(entry, keptName);
            keptBytes = kept.IsRegularFile ? (long)Math.Min(kept.Size, long.MaxValue)
                : measureTree && kept.IsDirectory ? TreeBytes(entry, keptName)
                : 0;
            return kept.IsDirectory || kept.IsRegularFile
                ? new RecoveryEntry(id, $"{FolderName}/{EntriesFolderName}/{id}/{name}", manifest)
                : null;
        }
        catch (Exception exception) when (exception is LinuxCallException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The bytes of the regular files beneath a kept directory, read through handles with an explicit stack, entering no
    /// link and no directory on another mount, at most <see cref="MaxWalkDepth"/> directories deep counting the kept
    /// directory itself.
    /// A part of the tree that cannot be read, or lies deeper than the bound, counts as nothing, as an entry whose manifest
    /// cannot be read does, so the manifest's size still stands for the directory when nothing of it can be read.
    /// </summary>
    private static long TreeBytes(SafeFileHandle entry, byte[] name)
    {
        long total = 0;
        var stack = new Stack<(SafeFileHandle Directory, Queue<byte[]> Children)>();
        try
        {
            Enter(stack, entry, name);
            while (stack.TryPeek(out var frame))
            {
                if (!frame.Children.TryDequeue(out var child))
                {
                    stack.Pop().Directory.Dispose();
                    continue;
                }

                try
                {
                    var stat = Linux.StatEntry(frame.Directory, child);
                    if (stat.IsRegularFile)
                    {
                        total = Sum(total, (long)Math.Min(stat.Size, long.MaxValue));
                    }
                    else if (stat.IsDirectory && stack.Count < MaxWalkDepth)
                    {
                        Enter(stack, frame.Directory, child);
                    }
                }
                catch (LinuxCallException)
                {
                    // Gone since its directory was read, or unreadable: nothing of it can be counted.
                }
            }
        }
        catch (LinuxCallException)
        {
            // The kept directory itself cannot be read; its manifest's size stands for it.
        }
        finally
        {
            while (stack.TryPop(out var frame))
            {
                frame.Directory.Dispose();
            }
        }

        return total;

        static void Enter(Stack<(SafeFileHandle Directory, Queue<byte[]> Children)> stack, SafeFileHandle parent, byte[] name)
        {
            var opened = Linux.OpenEntry(parent, name, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
            try
            {
                stack.Push((opened, new Queue<byte[]>(Linux.ReadDirectory(opened))));
            }
            catch
            {
                opened.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Removes a directory entry of <paramref name="parent"/> and everything beneath it, through handles only. The depth
    /// is checked again here because the tree can deepen after the check before the removal; such a removal stops at
    /// the bound with what was above it removed.
    /// </summary>
    private static void RemoveTree(SafeFileHandle parent, byte[] name, int depth)
    {
        if (depth > MaxWalkDepth)
        {
            throw TooDeep();
        }

        using (var directory = Linux.OpenEntry(parent, name, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined))
        {
            foreach (var child in Linux.ReadDirectory(directory))
            {
                StatxBuffer stat;
                try
                {
                    stat = Linux.StatEntry(directory, child);
                }
                catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
                {
                    continue;
                }

                if (stat.IsDirectory)
                {
                    RemoveTree(directory, child, depth + 1);
                }
                else
                {
                    Linux.UnlinkEntry(directory, child, directory: false);
                }
            }
        }

        Linux.UnlinkEntry(parent, name, directory: true);
    }

    private static string? Decode(byte[] name)
    {
        try
        {
            return StrictUtf8.GetString(name);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes an entry's manifest under its own name in a directory and flushes it and the directory to storage. Its
    /// object moves in only afterwards, so a manifest cut short can stand only beside an entry holding no object, which
    /// reads as no entry; writing it in place therefore needs no rename into place, and so no second flush of the
    /// directory, before the object moves.
    /// </summary>
    private static void WriteManifest(SafeFileHandle directory, string name, RecoveryManifest manifest)
    {
        using var file = Linux.OpenAt(
            directory,
            name,
            Linux.OpenReadWrite | Linux.OpenCreate | Linux.OpenExclusive | Linux.OpenNoFollow,
            Linux.ResolveConfined,
            FilePermissions.OwnerOnly);
        RandomAccess.Write(file, JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestFormat), fileOffset: 0);
        Linux.Sync(file);
        Linux.Sync(directory);
    }

    private static SafeFileHandle OpenOrCreate(SafeFileHandle parent, string name, bool owned)
    {
        try
        {
            Linux.MakeDirectory(parent, name, 0x1C0);
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
        {
            // The area already exists; it is opened below and must still be a real directory.
        }

        try
        {
            return Linux.OpenAt(parent, name, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
        }
        finally
        {
            if (owned)
            {
                parent.Dispose();
            }
        }
    }
}
