using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Local;

/// <summary>
/// The local event source: inotify watches on every directory of a root, turned into engine entries that carry the
/// identities the local client proves.
/// </summary>
/// <remarks>
/// <para>
/// Events say only that something happened to a name in a watched directory, and by the time they are read the name may
/// hold something else. Each detection therefore drains the queue, gathers the names it touched, and reads each one
/// again through the verified root. A name that holds an object is reported as changed or moved with the object's
/// identity, size, time and revision identifier; a name that no longer holds the object last seen there is reported as
/// deleted or moved away under that object's identity, unless the same identity turned up elsewhere in the same drain.
/// A write to a file advances its content stamp, so an edit that keeps size and modification time is still reported
/// as one.
/// </para>
/// <para>
/// An editor saves by writing a temporary file beside the original and renaming it over the original. Reported before
/// the rename, the temporary file is an object of its own to the engine, so the rename reaches it as a move over the
/// original rather than an edit of it, and the engine then removes the original's copy, or keeps the saved file under a
/// name-clash name. A new file, one at a name the watcher holds no object for, is therefore held back while its writer
/// still has it open, and, once closed, for <see cref="Quiet"/> after its last event when its name extends a sibling
/// file's name as a save's temporary name does. A new file is held for at most <see cref="LongestHold"/>, and one whose
/// name extends a sibling file's for at most <see cref="LongestSaveHold"/>, however long its writer keeps it open. Held back,
/// the temporary file is never seen, and the rename reaches the engine as the original's name now holding a new object,
/// which it reads as an edit. A hold placed in a directory whose children a listing has described in full is recorded in
/// the client's <see cref="FormingFiles"/>, so a listing of that directory leaves the name out as well. A held name that
/// is renamed away or deleted is read at once, and any other new file is reported at once.
/// </para>
/// <para>
/// An overflowed queue, a watch the kernel dropped, an unmount, a root that moved, a directory no longer where the
/// watcher placed it with nothing read in the same drain explaining why, or a new directory that cannot be watched leaves
/// the watcher's own map in doubt: every watch is placed again and the engine's skipped entry is reported, so the engine re-reads the whole root through the client after the watches are back. Until that read
/// lists a directory, a file at a name the watcher has not seen there is left to the listing, since it may have replaced
/// an object the engine knows at that name, which reported alone it would stand beside. A name that is not
/// valid UTF-8, a name that collides with another by case, or an entry that needs a listing's hold rules is a matter
/// for those rules alone, so the skipped entry is reported for it, after the entries of the drain's other names and with
/// the watches left in place. Where the watches cannot all be placed, for instance because the user's watch limit is
/// reached, the source reports why through <see cref="Degraded"/>, and the driver refuses the root rather than watching
/// part of it.
/// </para>
/// </remarks>
public sealed class InotifyEventLog : IEventLogClient<long>, IDisposable
{
    // Event bits from linux/inotify.h.
    private const uint Modify = 0x2;
    private const uint Attrib = 0x4;
    private const uint CloseWrite = 0x8;
    private const uint MovedFrom = 0x40;
    private const uint MovedTo = 0x80;
    private const uint Create = 0x100;
    private const uint Delete = 0x200;
    private const uint DeleteSelf = 0x400;
    private const uint MoveSelf = 0x800;
    private const uint Unmount = 0x2000;
    private const uint QueueOverflow = 0x4000;
    private const uint Ignored = 0x8000;
    private const uint OnlyDirectory = 0x1000000;
    private const uint ExcludeUnlinked = 0x4000000;
    private const uint IsDirectory = 0x40000000;

    /// <summary>
    /// The event that shows a writer holds a file open: a write, which a close for writing ends. A creation alone does not,
    /// since a hard link, a symbolic link, a device node and an empty file made and closed at once all raise it.
    /// </summary>
    private const uint Writing = Modify;

    /// <summary>The events a writer raises while it forms a file, as opposed to those that move or remove its name.</summary>
    private const uint Forming = Create | Writing | CloseWrite | Attrib;

    /// <summary>The events that move or remove a name, after which it is read at once even while held.</summary>
    private const uint Leaving = MovedFrom | MovedTo | Delete;

    private const uint WatchMask = Modify | Attrib | CloseWrite | MovedFrom | MovedTo | Create | Delete | DeleteSelf | MoveSelf | OnlyDirectory | ExcludeUnlinked;
    private const int EventHeaderSize = 16;

    /// <summary>The prefix of the engine's temporary download names, which it never synchronises.</summary>
    private const string EngineTemporaryPrefix = ".~";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly LinuxFileSystemClient _client;
    private readonly int _volumeId;
    private readonly long? _watchLimit;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<(long DirectoryId, string Name), HeldName> _held = [];
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly Dictionary<int, long> _directoryByWatch = [];
    private readonly Dictionary<long, Directory> _directories = [];
    private readonly HashSet<int> _deletedWatches = [];

    /// <summary>
    /// The directories a listing has described in full since the watches were last placed. Only in these does a name the
    /// watcher does not know hold an object the engine has never seen, so only here may a held name be left out of a listing.
    /// </summary>
    private readonly HashSet<long> _listed = [];

    /// <summary>
    /// The directories a listing has read to the end since the watches were last placed, whether or not it was then refused
    /// for entries it cannot represent. Only in these has the watcher seen every name a listing found, so only here did a
    /// name it has not seen hold nothing when the directory was last read.
    /// </summary>
    private readonly HashSet<long> _readThrough = [];

    /// <summary>
    /// Names a listing left out without the watcher holding them, read at the next drain as if written, so each is held or
    /// reported by the watcher's own rules and none stays out of every listing for want of an event.
    /// </summary>
    private readonly HashSet<(long DirectoryId, string Name)> _leftOut = [];

    /// <summary>
    /// When every watch was last in place, by the wall clock file birth times are written by. A file born after it raised
    /// its creation event here, so unless the watcher has reported it, the engine cannot know it.
    /// </summary>
    private DateTime? _watchedSince;

    /// <summary>Whether the last drain placed a watch on a directory new to the watcher.</summary>
    private bool _placedLast;
    private SafeFileHandle? _inotify;
    private bool _enabled;
    private bool _rebuild = true;
    private bool _rescan = true;

    /// <param name="client">The root's local client, whose listings and observations keep the watcher's map of the root current.</param>
    /// <param name="volumeId">The volume every batch of entries is reported under.</param>
    /// <param name="watchLimit">
    /// Stands in for the user's inotify watch limit where the kernel's cannot be lowered, as in a test: once the root holds
    /// this many watches, the next is refused as the kernel refuses one past the limit. Null, as in the service, leaves the
    /// kernel's limit as the only bound.
    /// </param>
    /// <param name="time">The clock a held new file's quiet is measured by; the system's when null.</param>
    public InotifyEventLog(LinuxFileSystemClient client, int volumeId, long? watchLimit = null, TimeProvider? time = null)
    {
        _client = client;
        _volumeId = volumeId;
        _watchLimit = watchLimit;
        _time = time ?? TimeProvider.System;
        _client.Observed += OnObserved;
        _client.Listed += OnListed;
        _client.ReadThrough += OnReadThrough;
        _client.MayBeForming = MayBeForming;
        _client.PathOfDirectory = PathOfDirectory;
    }

    /// <summary>
    /// How long a closed new file whose name extends a sibling file's name must go without an event before it is
    /// reported. A save closes its temporary file and renames it within moments.
    /// </summary>
    public static TimeSpan Quiet { get; } = TimeSpan.FromSeconds(2);

    /// <summary>The longest a new file is held back, however long its writer keeps it open, so a file written without pause is still synchronised.</summary>
    public static TimeSpan LongestHold { get; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest a new file whose name extends a sibling file's, as a save names its temporary file, is held back while
    /// its writer keeps it open. Released earlier, a slow save reaches the engine as a new file and its rename then removes
    /// the original's node; a temporary file its writer never renames still synchronises within this bound.
    /// </summary>
    public static TimeSpan LongestSaveHold { get; } = TimeSpan.FromHours(1);

    public event EventHandler<EventLogEntriesReceivedEventArgs<long>>? LogEntriesReceived;

    /// <summary>Gets why the root is not being watched, or null while every directory is watched.</summary>
    public string? Degraded { get; private set; }

    /// <summary>Gets the number of directories watched.</summary>
    public int WatchCount
    {
        get
        {
            lock (_gate)
            {
                return _directoryByWatch.Count;
            }
        }
    }

    /// <summary>
    /// Gets whether the next detection has anything to report: events waiting in the queue, watches still to place, a
    /// re-read asked for, a name a listing left out, or a held new file now due. Asking reads nothing from the queue, so a service can ask between
    /// passes whether to run one, and a disabled source never asks for a pass.
    /// </summary>
    public bool HasPendingChanges
    {
        get
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                return _enabled && (_rebuild || _rescan || _inotify is null || Linux.Readable(_inotify) || _leftOut.Count > 0
                    || _held.Any(pair => IsDue(pair.Key, pair.Value, now)));
            }
        }
    }

    /// <summary>
    /// Gets or sets the engine's answer, from its own store, to whether it holds an object of a name in a directory, the
    /// directory named by its identity; null where the store cannot answer. A listing leaves out a name the engine holds
    /// only when listings are already bound to the watcher's hold of that name.
    /// </summary>
    public Func<long, string, bool?>? EngineHoldsName { get; set; }

    /// <summary>
    /// Gets or sets the engine's answer, from its own store, to whether it holds an object of an identity, under whatever
    /// name; null where the store cannot answer. A file renamed where no watch could see it, or before the watcher reads the
    /// rename, is at a name the engine does not hold, and no listing leaves out an object the store answers for.
    /// </summary>
    public Func<long, bool?>? EngineHoldsObject { get; set; }

    /// <summary>Gets how many new files are held back while their writers form them.</summary>
    public int HeldCount
    {
        get
        {
            lock (_gate)
            {
                return _held.Count;
            }
        }
    }

    /// <summary>The UTC ticks of <see cref="WaitingSince"/>, or 0 while nothing waits; read without the watcher's lock.</summary>
    private long _waitingSinceTicks;

    /// <summary>
    /// Gets when a change was first found waiting unread in the watcher's queue, or null while nothing waits there. It is
    /// read without the watcher's lock, so status never waits on a drain.
    /// </summary>
    public DateTimeOffset? WaitingSince => Volatile.Read(ref _waitingSinceTicks) is var ticks and not 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    /// <summary>
    /// Stamps the moment a change is first found waiting in the queue, by asking only whether the queue can be read, so
    /// when the watcher reads its events, and every hold that rests on that, stays as it is. The engine asks for local
    /// changes only once it has read Proton's, so while a pass reads Proton whole nothing else looks at the queue, and this
    /// stamp is what shows how long a change has waited. A later check keeps the first stamp until a drain reads the queue,
    /// and a check whose poll of the queue fails leaves the stamp as it was.
    /// </summary>
    public void NoteWaiting()
    {
        lock (_gate)
        {
            try
            {
                if (Volatile.Read(ref _waitingSinceTicks) == 0 && _enabled && _inotify is not null && Linux.Readable(_inotify))
                {
                    Volatile.Write(ref _waitingSinceTicks, _time.GetUtcNow().UtcTicks);
                }
            }
            catch (LinuxCallException)
            {
                // The next check asks again; the drain reads the queue whatever this one could tell.
            }
        }
    }

    public void Enable()
    {
        lock (_gate)
        {
            _enabled = true;
            _rebuild = true;
            _rescan = true;
        }
    }

    public void Disable()
    {
        lock (_gate)
        {
            _enabled = false;
            Close();
        }
    }

    /// <summary>
    /// Places every watch, if they are not all in place, and returns why not every directory of the root can be watched,
    /// or null when every one is. Watches placed afresh are followed by a full re-read at the next detection.
    /// </summary>
    public string? EnsureWatched()
    {
        lock (_gate)
        {
            if (_enabled && (_rebuild || _inotify is null))
            {
                Rebuild();
                _rescan = true;
            }

            return Degraded;
        }
    }

    /// <summary>
    /// Drops every watch and places them all again before the next detection, as after the root's mount changed and the
    /// watches on the earlier mount can report nothing more.
    /// </summary>
    public void RequestRebuild()
    {
        lock (_gate)
        {
            _rebuild = true;
            _rescan = true;
        }
    }

    /// <summary>
    /// Asks for the watches to be placed again, if they are not all in place, and for a full re-read of the root at the
    /// next detection.
    /// </summary>
    public void RequestRescan()
    {
        lock (_gate)
        {
            _rescan = true;
            if (Degraded is not null)
            {
                _rebuild = true;
            }
        }
    }

    public Task GetEventsAsync()
    {
        List<EventLogEntry<long>> entries;
        lock (_gate)
        {
            if (!_enabled)
            {
                return Task.CompletedTask;
            }

            try
            {
                entries = Drain();
            }
            catch
            {
                // The events a failed drain had read are in no queue any more, so the watches are placed again and the root
                // read whole at the next detection, which finds whatever they said.
                _rebuild = true;
                throw;
            }
        }

        if (entries.Count > 0)
        {
            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<long>(entries) { VolumeId = _volumeId, Scope = string.Empty });
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _client.Observed -= OnObserved;
        _client.Listed -= OnListed;
        _client.ReadThrough -= OnReadThrough;
        _client.MayBeForming = null;
        _client.PathOfDirectory = null;
        lock (_gate)
        {
            _enabled = false;
            Close();
        }
    }

    private static EventLogEntry<long> Skipped() => new(EventLogChangeType.Skipped);

    private List<EventLogEntry<long>> Drain()
    {
        // Whatever follows takes every change out of the queue: it is read and each change reported or held under its own
        // bound, or, where the watches are placed again, the whole root is read again in its place.
        Volatile.Write(ref _waitingSinceTicks, 0);
        if (!_rebuild && _inotify is not null)
        {
            var (touched, lost, unrepresentable) = ReadQueue();
            if (lost)
            {
                WorkLedger.Count(WorkKind.WatchLosses);
            }

            // A name a listing left out is read as if written unless an event of its own already touched it this drain, or
            // the watcher holds it, whose open or closed state its events alone may set. With no event to say whether its
            // writer still has it open, a read lease answers, and a file whose lease cannot answer counts as open, so it is
            // held to its bound rather than released while a writer may still be forming it.
            foreach (var key in _leftOut)
            {
                if (!_held.ContainsKey(key) && (key.DirectoryId == _client.RootId || _directories.ContainsKey(key.DirectoryId))
                    && !touched.Any(touch => touch.DirectoryId == key.DirectoryId && touch.Name == key.Name)
                    && PathOf(key.DirectoryId) is { } parentPath)
                {
                    var open = _client.OpenForWriting(parentPath, key.DirectoryId, key.Name) != false;
                    touched.Add(new Touch(key.DirectoryId, key.Name, Written: true, Forming: true, Open: open));
                }
            }

            _leftOut.Clear();
            if (!lost && Resolve(HoldNewFiles(touched), unrepresentable) is { } entries)
            {
                if (!_rescan)
                {
                    return entries;
                }

                // A re-read was asked for as well; the entries go first so that nothing they describe waits for it.
                _rescan = false;
                entries.Add(Skipped());
                return entries;
            }

            _rebuild = true;
        }

        if (_rebuild)
        {
            Rebuild();
            _rescan = true;
        }

        if (!_rescan)
        {
            return [];
        }

        _rescan = false;
        return [Skipped()];
    }

    /// <summary>
    /// Drops every watch and places one on each directory of the root, recording why if that fails. Holds survive, so a
    /// file the watcher held while its writer kept it open is still held, and still left out of listings, by the new watches.
    /// </summary>
    private void Rebuild()
    {
        Close(keepHolds: true);
        _rebuild = false;
        try
        {
            _inotify = Linux.InotifyInit();
        }
        catch (LinuxCallException exception)
        {
            Degraded = $"Couldn't start watching folders for changes: {exception.Message}";
            return;
        }

        try
        {
            foreach (var directory in _client.Directories(string.Empty, _client.RootId))
            {
                Watch(directory, startParentId: default);
            }
        }
        catch (Exception exception) when (exception is LinuxCallException or FileSystemClientException<long>)
        {
            Close();
            Degraded = exception is LinuxCallException { Errno: Linux.ENOSPC }
                ? WatchLimitReached(_watchLimit ?? UserWatchLimit())
                : $"Couldn't watch all folders for changes: {exception.Message}";
            return;
        }

        Degraded = null;
        _watchedSince = DateTime.UtcNow;
        foreach (var key in _held.Keys.Where(key => key.DirectoryId != _client.RootId && !_directories.ContainsKey(key.DirectoryId)).ToList())
        {
            _held.Remove(key);
        }
    }

    /// <summary>Places a watch on one opened directory and records where it is.</summary>
    /// <param name="directory">The opened directory to watch.</param>
    /// <param name="startParentId">The parent of the walk's starting directory, which the walk itself cannot see.</param>
    private void Watch(WatchedDirectory directory, long startParentId)
    {
        if (_directoryByWatch.Count >= _watchLimit)
        {
            throw new LinuxCallException("inotify_add_watch", Linux.ENOSPC);
        }

        var watch = Linux.InotifyWatch(_inotify!, directory.Handle, WatchMask);
        var parentId = directory.ParentId != default ? directory.ParentId : startParentId;
        var children = _directories.TryGetValue(directory.Id, out var known) ? known.Children : new Children();
        _directoryByWatch[watch] = directory.Id;
        _directories[directory.Id] = new Directory(parentId, directory.Name, watch, children);
    }

    /// <summary>
    /// Drops every watch and everything known about the root's directories, which only a full re-read restores, and every
    /// hold unless <paramref name="keepHolds"/>, as when the watches are placed again at once.
    /// </summary>
    private void Close(bool keepHolds = false)
    {
        _inotify?.Dispose();
        _inotify = null;
        _directoryByWatch.Clear();
        _directories.Clear();
        _deletedWatches.Clear();
        if (!keepHolds)
        {
            _held.Clear();
        }

        _listed.Clear();
        _readThrough.Clear();
        _leftOut.Clear();
        _watchedSince = null;
        _client.Forming.Clear();
    }

    /// <summary>
    /// Reads every queued event, returning the names they touched, whether anything was lost, and whether a name was
    /// touched that no entry can carry.
    /// </summary>
    private (List<Touch> Touched, bool Lost, bool Unrepresentable) ReadQueue()
    {
        var touched = new List<Touch>();
        var unrepresentable = false;
        var index = new Dictionary<(long, string), int>();
        int read;
        while ((read = Linux.ReadEvents(_inotify!, _buffer)) > 0)
        {
            for (var offset = 0; offset + EventHeaderSize <= read;)
            {
                var watch = BinaryPrimitives.ReadInt32LittleEndian(_buffer.AsSpan(offset));
                var mask = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(offset + 4));
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(offset + 12));
                var nameBytes = _buffer.AsSpan(offset + EventHeaderSize, length).TrimEnd((byte)0);
                offset += EventHeaderSize + length;
                WorkLedger.Count(WorkKind.WatchEvents);

                if ((mask & (QueueOverflow | Unmount)) != 0)
                {
                    return (touched, true, unrepresentable);
                }

                if (!_directoryByWatch.TryGetValue(watch, out var directoryId))
                {
                    continue;
                }

                if ((mask & DeleteSelf) != 0)
                {
                    _deletedWatches.Add(watch);
                }

                if ((mask & Ignored) != 0)
                {
                    // The kernel dropped the watch. After its directory was deleted that is expected; otherwise
                    // changes beneath it would go unseen.
                    _directoryByWatch.Remove(watch);
                    if (!_deletedWatches.Remove(watch))
                    {
                        return (touched, true, unrepresentable);
                    }

                    continue;
                }

                if ((mask & MoveSelf) != 0 && directoryId == _client.RootId)
                {
                    return (touched, true, unrepresentable);
                }

                if (nameBytes.Length == 0)
                {
                    continue;
                }

                string name;
                try
                {
                    name = StrictUtf8.GetString(nameBytes);
                }
                catch (DecoderFallbackException)
                {
                    // Read on, so a lost queue behind it is still noticed.
                    unrepresentable = true;
                    continue;
                }

                if (name.StartsWith(EngineTemporaryPrefix, StringComparison.Ordinal)
                    || (directoryId == _client.RootId && name.Equals(RecoveryArea.FolderName, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var written = (mask & (Modify | CloseWrite)) != 0;
                var file = (mask & IsDirectory) == 0;
                var forming = file && (mask & Forming) != 0;
                var leaving = (mask & Leaving) != 0;
                var movedAway = (mask & MovedFrom) != 0;
                var created = file && (mask & Create) != 0;

                // Events reach the queue in order, so a file is open for writing after its last write until a close
                // for writing follows it.
                bool? open = !file ? null : (mask & CloseWrite) != 0 ? false : (mask & Writing) != 0 ? true : null;
                if (index.TryGetValue((directoryId, name), out var at))
                {
                    var earlier = touched[at];
                    touched[at] = earlier with
                    {
                        Written = earlier.Written || written,
                        Forming = earlier.Forming || forming,
                        Leaving = earlier.Leaving || leaving,
                        Open = open ?? earlier.Open,
                        Created = earlier.Created || created,
                        MovedAway = earlier.MovedAway || movedAway,
                    };
                }
                else
                {
                    index[(directoryId, name)] = touched.Count;
                    touched.Add(new Touch(directoryId, name, written, forming, leaving, open ?? false, created, movedAway));
                }
            }
        }

        return (touched, false, unrepresentable);
    }

    /// <summary>
    /// The touched names to read in this drain. A new file, at a name holding no object the watcher knows, is held back
    /// while its writer has it open, or while it is closed but its name extends a sibling file's; a held name this drain
    /// moved or removed is read at once, and one that is due is read as written. A held name whose directory the watcher
    /// no longer holds is dropped, since whatever removed or moved that directory is reported with everything beneath it.
    /// </summary>
    private List<Touch> HoldNewFiles(List<Touch> touched)
    {
        var now = _time.GetUtcNow();
        var read = new List<Touch>(touched.Count);
        foreach (var touch in touched)
        {
            var key = (touch.DirectoryId, touch.Name);
            var held = _held.TryGetValue(key, out var earlier) ? earlier : (HeldName?)null;
            if (touch.Leaving || !touch.Forming || (held is null && KnowsChild(touch.DirectoryId, touch.Name)))
            {
                Release(key);
                read.Add(touch);
            }
            else if (touch.Open || ExtendsSibling(touch.DirectoryId, touch.Name))
            {
                _held[key] = new HeldName(held?.First ?? now, now, touch.Open, held?.Created == true || touch.Created);
                if (_listed.Contains(key.DirectoryId))
                {
                    _client.Forming.Hold(key.DirectoryId, key.Name);
                }
            }
            else
            {
                Release(key);
                read.Add(touch with { Written = true });
            }
        }

        foreach (var (key, held) in _held.Where(pair => IsDue(pair.Key, pair.Value, now)).ToList())
        {
            Release(key);
            if (key.DirectoryId == _client.RootId || _directories.ContainsKey(key.DirectoryId))
            {
                read.Add(new Touch(key.DirectoryId, key.Name, Written: true));
            }
        }

        return read;
    }

    /// <summary>
    /// Whether a held name is to be read now. Its bound is judged against the directory as the watcher knows it at that
    /// moment, so a save's temporary file held before its directory was read takes the save's bound once the original is
    /// known.
    /// </summary>
    private bool IsDue((long DirectoryId, string Name) key, HeldName held, DateTimeOffset now) =>
        held.Due(now, ExtendsSibling(key.DirectoryId, key.Name) ? LongestSaveHold : LongestHold);

    /// <summary>Ends a hold, so listings show the name again from the moment the watcher reads it.</summary>
    private void Release((long DirectoryId, string Name) key)
    {
        _held.Remove(key);
        _client.Forming.Release(key.DirectoryId, key.Name);
    }

    /// <summary>
    /// Whether a listing leaves out a file the watcher has never described. Events are read only when the engine asks for
    /// them, so a listing can meet a save's temporary file before they are read: within the millisecond a save takes, or for
    /// as long as a whole read keeps the engine from asking. Only a file the watcher holds, or one named as a save's
    /// temporary file, is a candidate. None the engine's store holds by its identity, under any name, is ever left out, since
    /// the engine would read that as the file's deletion, nor one it holds by that name there, unless listings are already
    /// bound to a hold of the name, which the watcher places only on a name it has not described. In a directory listed in
    /// full since the watches were placed, a name the watcher does not know is one it has not yet reported, and is left out
    /// unless the store holds it. Elsewhere the store's answer decides, the name left out only when the store holds nothing
    /// of it; where the store cannot answer, only a file proved new since the watches is, seen created while held or born
    /// after every watch was in place. A name left out that the watcher does not hold is read at its next drain, so the
    /// watcher's own rules hold or report it. A drain reads only names in directories the watcher holds, so a listing of
    /// any other directory leaves nothing out.
    /// </summary>
    /// <param name="directoryId">The identity of the directory being listed.</param>
    /// <param name="name">The file's name in that directory.</param>
    /// <param name="born">The file's birth time, or null where the file system records none, which never proves it new.</param>
    /// <param name="isListedFile">Whether a name may be that of a file the listing read, which a save's temporary name is matched against.</param>
    /// <param name="identity">Reads the file's identity, which opens it, so it is asked only for a file about to be left out.</param>
    private bool MayBeForming(long directoryId, string name, DateTime? born, Func<string, bool> isListedFile, Func<long?> identity)
    {
        lock (_gate)
        {
            if (_client.Forming.IsHeld(directoryId, name))
            {
                return !EngineHoldsFile(identity);
            }

            if (KnowsChild(directoryId, name) || !_directories.ContainsKey(directoryId))
            {
                return false;
            }

            var key = (directoryId, name);
            var held = _held.TryGetValue(key, out var hold);
            var listed = _listed.Contains(directoryId);
            var candidate = listed ? ExtendsSibling(directoryId, name) : held || Extends(name, sibling => sibling != name && isListedFile(sibling));
            if (!candidate)
            {
                return false;
            }

            var engineHolds = EngineHoldsName?.Invoke(directoryId, name);
            if (engineHolds != true && EngineHoldsFile(identity))
            {
                return false;
            }

            var leftOut = engineHolds != true && (listed || engineHolds == false || (held && hold.Created) || born > _watchedSince);
            if (leftOut && !held)
            {
                _leftOut.Add(key);
            }

            return leftOut;
        }
    }

    /// <summary>Whether the engine's store holds the object now at a name, whatever name it holds that object under.</summary>
    private bool EngineHoldsFile(Func<long?> identity) =>
        EngineHoldsObject is { } holds && identity() is { } id && holds(id) == true;

    /// <summary>
    /// Marks a directory's children as seen in full, which a listing of it has just done, and binds every listing from now
    /// on to the holds placed in it before, which until now bound only the watcher.
    /// </summary>
    private void OnListed(long directoryId)
    {
        lock (_gate)
        {
            if (directoryId == _client.RootId || _directories.ContainsKey(directoryId))
            {
                _listed.Add(directoryId);
                foreach (var (heldIn, name) in _held.Keys.Where(key => key.DirectoryId == directoryId))
                {
                    _client.Forming.Hold(heldIn, name);
                }
            }
        }
    }

    /// <summary>Marks a directory as read to the end by a listing, which has just described every name it found there.</summary>
    private void OnReadThrough(long directoryId)
    {
        lock (_gate)
        {
            if (directoryId == _client.RootId || _directories.ContainsKey(directoryId))
            {
                _readThrough.Add(directoryId);
            }
        }
    }

    private bool KnowsChild(long directoryId, string name) =>
        _directories.TryGetValue(directoryId, out var directory) && directory.Children.TryGet(name, out _);

    /// <summary>
    /// Whether a name is a sibling file's name with a suffix after a dot, as <c>notes.md.tmp.4242.3f9a</c> extends
    /// <c>notes.md</c>, or the same behind a leading dot, as <c>.notes.md.Xy12Ab</c> does: the names a save gives the
    /// temporary file it renames over the original.
    /// </summary>
    private bool ExtendsSibling(long directoryId, string name) =>
        _directories.TryGetValue(directoryId, out var directory)
        && Extends(name, sibling => directory.Children.TryGet(sibling, out var child) && !child.IsDirectory);

    /// <summary>Whether a name is another name with a suffix after a dot, or the same behind a leading dot.</summary>
    private static bool Extends(string name, Func<string, bool> isSibling)
    {
        for (var dot = name.IndexOf('.', 1); dot > 0; dot = name.IndexOf('.', dot + 1))
        {
            if (Sibling(name[..dot]) || (name[0] == '.' && Sibling(name[1..dot])))
            {
                return true;
            }
        }

        return false;

        bool Sibling(string candidate) => candidate.Length > 0 && isSibling(candidate);
    }

    /// <summary>
    /// Reads the touched names again and turns the results into entries, or returns null when the watcher's own map can no
    /// longer be trusted and the watches must be placed again. A name no entry can carry needs a listing's hold rules, so
    /// it asks for a re-read of the root beside the entries of the other names. Those are never given up for it: the
    /// re-read places no watch on a directory new in the same drain, and a listing that is refused tells the engine
    /// nothing of a file replaced beside the name that refused it.
    /// </summary>
    /// <param name="touched">The names to read.</param>
    /// <param name="unread">Whether the drain already met a name it could learn no object's identity from.</param>
    private List<EventLogEntry<long>>? Resolve(List<Touch> touched, bool unread)
    {
        var present = new List<(int Depth, EventLogEntry<long> Entry, Children? Siblings)>();
        var presentIds = new HashSet<long>();

        // Files met whose own identity is in no entry of this drain, so a tree without links adds next to nothing.
        var presentObjects = new HashSet<long>();
        var placed = new HashSet<long>();
        var vanished = new List<(Touch Touch, Child Child)>();
        var pending = touched;

        // A directory moved in this drain is found at its new place before the names inside it are read, so reading
        // repeats while it makes progress.
        while (pending.Count > 0)
        {
            var unresolved = new List<Touch>();
            foreach (var touch in pending)
            {
                var parentPath = PathOf(touch.DirectoryId);
                if (parentPath is null)
                {
                    unresolved.Add(touch);
                    continue;
                }

                // The child last seen at the name, read before the entry is, because describing it updates the map.
                Child? prior = _directories.TryGetValue(touch.DirectoryId, out var holder) && holder.Children.TryGet(touch.Name, out var seen) ? seen : null;
                var reading = _client.ReadEntry(parentPath, touch.DirectoryId, touch.Name, touch.Written);
                switch (reading.Kind)
                {
                    case EntryReadingKind.ParentMoved:
                        unresolved.Add(touch);
                        break;

                    case EntryReadingKind.NeedsListing:
                        unread = true;
                        break;

                    case EntryReadingKind.Withheld:
                        break;

                    case EntryReadingKind.Absent:
                        if (prior is { } gone)
                        {
                            vanished.Add((touch, gone));
                            holder!.Children.Remove(touch.Name);
                        }

                        break;

                    case EntryReadingKind.Present:
                        var info = reading.Info!;
                        if (info.Id != reading.ObjectId)
                        {
                            presentObjects.Add(reading.ObjectId);
                        }

                        // A file at a name the watcher has not seen, in a directory no listing has read since the watches
                        // were placed, may have replaced an object the engine knows there, and nothing says which. Reported
                        // alone it would stand beside that object, which the directory's listing would then find gone and
                        // remove from Proton. Such a directory is still to be listed, by the whole read that follows every
                        // placing of the watches or, for a directory new to the engine, by its first enumeration, and that
                        // listing reports the file as an edit of whatever the name held, so the file is left to it.
                        if (prior is null && !info.Attributes.HasFlag(FileAttributes.Directory) && !_readThrough.Contains(touch.DirectoryId))
                        {
                            if (_directories.TryGetValue(touch.DirectoryId, out var described))
                            {
                                described.Children.Remove(touch.Name);
                            }

                            presentObjects.Add(reading.ObjectId);
                            break;
                        }

                        // A different identity now holds the name, as after a save that renames a new file over the old
                        // one, or a link that gives the same file a second name: the old identity is reported away
                        // first, which the engine reads as an edit of the file it holds there.
                        if (prior is { } replaced && replaced.Id != info.Id)
                        {
                            vanished.Add((touch, replaced));
                        }

                        if (info.Attributes.HasFlag(FileAttributes.Directory) && !TrackDirectory(info, touch.DirectoryId, placed))
                        {
                            return null;
                        }

                        presentIds.Add(info.Id);
                        present.Add((info.Path.Count(c => c == '/'), ChangedOrMoved(info), holder?.Children));
                        break;
                }
            }

            if (unresolved.Count == pending.Count)
            {
                // Names in a directory that is no longer where it was: something moved that the drain does not explain,
                // unless the directory itself went away in this drain. A deleted directory took what it held with it. One
                // still watched was only moved, and holds the name wherever it now is: reported away, a file would still
                // read as gone once the directory was found again, so the name counts as unread.
                foreach (var touch in unresolved)
                {
                    if (!WithinVanished(touch.DirectoryId, vanished, presentIds))
                    {
                        return null;
                    }

                    if (!_directories.TryGetValue(touch.DirectoryId, out var directory))
                    {
                        continue;
                    }

                    if (_directoryByWatch.ContainsKey(directory.Watch))
                    {
                        unread = true;
                    }
                    else if (directory.Children.TryGet(touch.Name, out var child))
                    {
                        vanished.Add((touch, child));
                        directory.Children.Remove(touch.Name);
                    }
                }

                break;
            }

            pending = unresolved;
        }

        // Which names collide is known only once every name of the drain has been read, so that both of a pair are left to
        // the listing, whichever was read first.
        var colliding = present.RemoveAll(item => item.Siblings?.CollidesByCase(item.Entry.Name!) == true);
        _rescan |= unread || colliding > 0;

        var entries = new List<EventLogEntry<long>>();
        foreach (var (touch, child) in vanished)
        {
            if (presentIds.Contains(child.Id))
            {
                continue;
            }

            var parentPath = PathOf(touch.DirectoryId);
            entries.Add(new EventLogEntry<long>(EventLogChangeType.DeletedOrMovedFrom)
            {
                Id = child.Id,
                ParentId = touch.DirectoryId,
                Name = touch.Name,
                Path = parentPath is null ? touch.Name : Join(parentPath, touch.Name),
                Attributes = child.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal,
            });
        }

        entries.AddRange(present.OrderBy(item => item.Depth).Select(item => item.Entry));

        // Behind a name that could not be read may be the very object missing here, whose watch or baseline is then still
        // wanted. A directory moved into one new in this drain was met by the walk that watched the new one. A file moved
        // into a directory before its watch was in place raised no event there, and its departure was queued before that
        // watch, so it is read in the drain that places the watch or in the next: a file moved away in either may be in the
        // new directory. One met at another name in this drain, at a name left to its directory's listing as well, is not
        // gone either. Without its baseline a file's content would be sent again.
        var mayHaveMovedUnseen = placed.Count > 0 || _placedLast;
        _placedLast = placed.Count > 0;
        if (!unread)
        {
            foreach (var (touch, child) in vanished.Where(item => !presentIds.Contains(item.Child.Id)))
            {
                if (!child.IsDirectory)
                {
                    if (!(mayHaveMovedUnseen && touch.MovedAway) && !presentObjects.Contains(child.Id))
                    {
                        _client.Content.Store.Forget(child.Id);
                    }
                }
                else if (!placed.Contains(child.Id))
                {
                    Unwatch(child.Id);
                }
            }
        }

        return entries;
    }

    /// <summary>
    /// Keeps a present directory's place current, and watches it and everything beneath it if it is new to the watcher,
    /// adding each directory it watches to <paramref name="placed"/>; false when they cannot all be walked and watched.
    /// </summary>
    private bool TrackDirectory(NodeInfo<long> info, long parentId, HashSet<long> placed)
    {
        if (_directories.TryGetValue(info.Id, out var known))
        {
            _directories[info.Id] = known with { ParentId = parentId, Name = info.Name };
            return true;
        }

        try
        {
            foreach (var directory in _client.Directories(info.Path, info.Id))
            {
                Watch(directory, parentId);
                placed.Add(directory.Id);
            }
        }
        catch (Exception exception) when (exception is LinuxCallException or FileSystemClientException<long>)
        {
            return false;
        }

        return true;
    }

    /// <summary>Removes the watches on a directory and every directory the watcher holds beneath it.</summary>
    private void Unwatch(long directoryId)
    {
        var doomed = _directories.Keys.Where(id => IsWithin(id, directoryId)).ToList();
        foreach (var id in doomed)
        {
            var directory = _directories[id];
            if (directory.Watch >= 0 && _inotify is not null)
            {
                Linux.InotifyUnwatch(_inotify, directory.Watch);
                _directoryByWatch.Remove(directory.Watch);
            }

            _directories.Remove(id);
            _listed.Remove(id);
            _readThrough.Remove(id);
        }
    }

    /// <summary>
    /// Whether a directory lies at or beneath another, following each directory's parent until the ancestor, the root or a
    /// directory the map does not hold. A chain longer than the map's <paramref name="count"/> entries can only be a
    /// cycle, and lies beneath nothing, so a parent map that loops ends the walk rather than holding the watcher's lock.
    /// </summary>
    internal static bool Descends(long id, long ancestorId, long rootId, int count, Func<long, long?> parentOf)
    {
        var current = id;
        for (var steps = 0; steps <= count; steps++)
        {
            if (current == ancestorId)
            {
                return true;
            }

            if (current == rootId || parentOf(current) is not { } parent)
            {
                return false;
            }

            current = parent;
        }

        return false;
    }

    private bool IsWithin(long id, long ancestorId) =>
        Descends(id, ancestorId, _client.RootId, _directories.Count, current => _directories.TryGetValue(current, out var directory) ? directory.ParentId : null);

    private bool WithinVanished(long directoryId, List<(Touch Touch, Child Child)> vanished, HashSet<long> presentIds) =>
        vanished.Any(item => item.Child.IsDirectory && !presentIds.Contains(item.Child.Id) && IsWithin(directoryId, item.Child.Id));

    /// <summary>The relative path of a watched directory, or null when its place is not fully known.</summary>
    private string? PathOf(long directoryId)
    {
        var names = new Stack<string>();
        var current = directoryId;
        while (current != _client.RootId)
        {
            if (!_directories.TryGetValue(current, out var directory) || names.Count > _directories.Count)
            {
                return null;
            }

            names.Push(directory.Name);
            current = directory.ParentId;
        }

        return string.Join('/', names);
    }

    /// <summary>The path of a directory as the last events read tell it, or null where its place is not known.</summary>
    private string? PathOfDirectory(long directoryId)
    {
        lock (_gate)
        {
            return PathOf(directoryId);
        }
    }

    private static string Join(string parentPath, string name) => parentPath.Length == 0 ? name : $"{parentPath}/{name}";

    /// <summary>The entry for a name that holds an object, which is a move or a change to the engine, or a file it does not know.</summary>
    /// <remarks>
    /// The engine remembers the size and modification time of each file it wrote, and takes the first entry that gives both
    /// as the report of its own writing, whatever the revision identifier says. A download into a directory not watched yet
    /// raises no event, so that entry may be a later edit that kept both, and the edit would never be sent. The size is given
    /// where the engine reads it without that comparison, and the identifier alone then says whether the content changed.
    /// </remarks>
    private static EventLogEntry<long> ChangedOrMoved(NodeInfo<long> info) =>
        new(EventLogChangeType.ChangedOrMoved)
        {
            Id = info.Id,
            ParentId = info.ParentId,
            Name = info.Name,
            Path = info.Path,
            Attributes = info.Attributes,
            LastWriteTimeUtc = info.LastWriteTimeUtc,
            SizeOnStorage = info.Attributes.HasFlag(FileAttributes.Directory) ? null : info.Size,
            RevisionId = info.RevisionId,
        };

    /// <summary>What a root reports when the kernel refuses another watch because the user's limit is reached, which names the setting to raise.</summary>
    internal static string WatchLimitReached(long? limit) =>
        $"The system's limit of {(limit is { } value ? value.ToString(CultureInfo.InvariantCulture) : "unknown")} folder watches was reached. Sync can't watch every folder. Increase fs.inotify.max_user_watches to allow it";

    /// <summary>The inotify watches the kernel lets this user hold, or null when its setting cannot be read.</summary>
    public static long? UserWatchLimit()
    {
        try
        {
            return long.TryParse(File.ReadAllText("/proc/sys/fs/inotify/max_user_watches").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit) ? limit : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Keeps the watcher's map of each directory's children current with everything the client describes.</summary>
    private void OnObserved(long parentId, string name, long id, bool isDirectory)
    {
        lock (_gate)
        {
            if (!_directories.TryGetValue(parentId, out var directory))
            {
                if (parentId != _client.RootId)
                {
                    return;
                }

                directory = new Directory(default, string.Empty, -1, new Children());
                _directories[parentId] = directory;
            }

            directory.Children.Set(name, new Child(id, isDirectory));
            if (isDirectory && _directories.TryGetValue(id, out var child))
            {
                _directories[id] = child with { ParentId = parentId, Name = name };
            }

            // The engine now knows the file, so a hold of its name would leave it out of the next listing, which the engine
            // would read as the file's deletion. A hold placed before a directory's first listing can reach such a file.
            if (!isDirectory)
            {
                Release((parentId, name));
            }
        }
    }

    /// <summary>
    /// A name in a watched directory that one or more events touched: whether any of them wrote to it, whether any formed a
    /// file there, whether any moved or removed the name, whether the file was still open for writing after them, whether
    /// one of them created a file there, and whether one moved what the name held to another.
    /// </summary>
    private readonly record struct Touch(
        long DirectoryId, string Name, bool Written, bool Forming = false, bool Leaving = false, bool Open = false, bool Created = false, bool MovedAway = false);

    /// <summary>
    /// A new file held back while it is formed: when a drain first and last saw an event for it, whether its writer still
    /// had it open, and whether the watcher saw it created, which proves it new since the watches were placed. An open file
    /// is due only at its longest hold; a closed one once it has been quiet.
    /// </summary>
    private readonly record struct HeldName(DateTimeOffset First, DateTimeOffset Last, bool Open, bool Created)
    {
        public bool Due(DateTimeOffset now, TimeSpan longest) => (!Open && now - Last >= Quiet) || now - First >= longest;
    }

    private readonly record struct Child(long Id, bool IsDirectory);

    /// <summary>A watched directory's place, its watch descriptor (-1 when none) and the children last seen in it.</summary>
    private sealed record Directory(long ParentId, string Name, int Watch, Children Children);

    /// <summary>The children of one directory by name, with a count of each case-folded name for collision checks.</summary>
    private sealed class Children
    {
        private readonly Dictionary<string, Child> _byName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _folded = new(StringComparer.OrdinalIgnoreCase);

        public bool TryGet(string name, out Child child) => _byName.TryGetValue(name, out child);

        public void Set(string name, Child child)
        {
            if (_byName.TryAdd(name, child))
            {
                _folded[name] = _folded.GetValueOrDefault(name) + 1;
            }
            else
            {
                _byName[name] = child;
            }
        }

        public void Remove(string name)
        {
            if (_byName.Remove(name))
            {
                var count = _folded[name] - 1;
                if (count == 0)
                {
                    _folded.Remove(name);
                }
                else
                {
                    _folded[name] = count;
                }
            }
        }

        /// <summary>Whether another name in the directory equals this one apart from case.</summary>
        public bool CollidesByCase(string name) => _folded.GetValueOrDefault(name) > (_byName.ContainsKey(name) ? 1 : 0);
    }
}
