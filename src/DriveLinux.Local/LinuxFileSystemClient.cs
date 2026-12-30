using System.Runtime.CompilerServices;
using System.Text;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;

namespace DriveLinux.Local;

/// <summary>
/// The engine's local file system client for one root on Linux. Every request reaches the root's objects through its
/// <see cref="ConfinedRoot"/>, which opens the root afresh, proves it is the registered storage and resolves the path
/// beneath that handle with no symlink and no mount crossing, then checks that the object found is the identity the
/// engine expects.
/// </summary>
/// <remarks>
/// <para>
/// A directory the client cannot represent faithfully fails enumeration with an error the engine answers by leaving
/// that directory's known state untouched. Reporting the awkward entry as ignored instead would make the engine mark an
/// object it already knows as deleted, and the deletion would reach Proton.
/// </para>
/// <para>
/// <see cref="FileSystemErrorCode.ObjectNotFound"/> is never returned; a missing object or a missing directory on the
/// way to it is reported with the codes <see cref="ConfinedRoot"/> chooses.
/// </para>
/// </remarks>
public sealed class LinuxFileSystemClient : IFileSystemClient<long>
{
    internal const string EditConflictNamePattern = "{OriginalName} (# Edit conflict {CurrentDate} {RandomSuffix}C #){.Extension}";
    /// <summary>
    /// The hidden name downloads are written under before they become the target; the engine is configured with the
    /// same pattern, and its exclusion filter ignores these names.
    /// </summary>
    public const string TempFileNamePattern = ".~{OriginalName}-Temp-{RandomSuffix}.tmp";

    private readonly LocalRootBinding _binding;
    private readonly RootInfo<long> _rootInfo;
    private long _listingsCompleted;
    private long _listingsHeld;

    public LinuxFileSystemClient(LocalRootBinding binding, RootInfo<long> rootInfo, CoverageReport coverage, RecoveryArea recovery)
    {
        if (rootInfo.NodeId != binding.RootNodeId)
        {
            throw new ArgumentException("The root information names a different root directory than the binding.", nameof(rootInfo));
        }

        _binding = binding;
        _rootInfo = rootInfo;
        Root = new ConfinedRoot(binding, coverage);
        Recovery = recovery;
        Receipts = new DownloadReceipts(Root, directoryId => PathOfDirectory?.Invoke(directoryId));
        Recoveries = new RecoveryActions(Root);
    }

    /// <summary>Gets where objects the client cannot represent are recorded.</summary>
    public CoverageReport Coverage => Root.Coverage;

    /// <summary>
    /// Gets or sets the names the engine reserves at the top of a root and never synchronises, compared as the engine
    /// compares them, without regard to case; an entry so named is reported as a coverage gap rather than left silent.
    /// </summary>
    public IReadOnlyCollection<string> ReservedTopLevelNames { get; set; } = [];

    /// <summary>
    /// Gets or sets whether the root's exclusion rules keep out an object, by its path relative to the root and whether
    /// it is a directory. An entry the rules keep out that cannot be opened is passed over rather than refusing its
    /// directory's listing, since neither side ever synchronises it; one that can be opened is listed as any other, so the
    /// exclusion filter above the client still reports it as excluded.
    /// </summary>
    public Func<string, bool, bool> Excluded { get; set; } = static (_, _) => false;

    /// <summary>
    /// Gets or sets the errno with which an open of an entry is refused, a listing's or the watcher's, by the entry's path
    /// relative to the root, in place of opening it. Tests run as root inside a user namespace, where the kernel refuses no open of a
    /// directory they made, so a refused open such as a drive's lost+found gives cannot otherwise be reached there.
    /// </summary>
    internal Func<string, int?>? RefusedOpen { get; set; }

    /// <summary>Gets the root's storage, through which every object of the root is reached.</summary>
    internal ConfinedRoot Root { get; }

    /// <summary>Gets the checks and clean-ups that settle what a download committed or left behind.</summary>
    public DownloadReceipts Receipts { get; }

    /// <summary>Gets the explicit decisions a person or a script can take on the root's recovery area.</summary>
    public RecoveryActions Recoveries { get; }

    /// <summary>The mount the work in progress was verified on, or null until one is first pinned.</summary>
    public MountInstance? PinnedMount => Root.PinnedMount;

    /// <summary>
    /// Directory listings completed and listings refused because the directory is held, counted since the client was
    /// created. A detection pass that only met held directories has nothing more it can do until a cause is removed.
    /// </summary>
    public (long Completed, long Held) Listings => (Interlocked.Read(ref _listingsCompleted), Interlocked.Read(ref _listingsHeld));

    /// <summary>Local files held back from the engine while a new root's first synchronisation runs.</summary>
    public AdoptionCandidates Adoption { get; } = new();

    /// <summary>New files the watcher holds back while their writers form them, which every listing leaves out as well.</summary>
    public FormingFiles Forming { get; } = new();

    /// <summary>
    /// The watcher's test of a regular file a listing finds, given the file's birth time where the file system records one,
    /// a test of whether a name may be that of a file the listing read and a way to read the file's identity: whether the file
    /// is one the engine cannot know yet that the watcher holds, or that is named as a save's temporary file. Such a file is
    /// left out of the listing. The watcher reads its events only when the engine asks for them, which a whole read can put
    /// off well past the quiet.
    /// </summary>
    internal Func<long, string, DateTime?, Func<string, bool>, Func<long?>, bool>? MayBeForming { get; set; }

    /// <summary>The watcher's answer to where the directory with an identity lies, by its path relative to the root, or null where it holds no such directory.</summary>
    internal Func<long, string?>? PathOfDirectory { get; set; }

    /// <summary>Gets or sets the store of content baselines behind each file's revision identifier.</summary>
    public IContentBaselines ContentBaselines
    {
        get => Content.Store;
        set => Content = new ContentTracker(value);
    }

    internal ContentTracker Content { get; private set; } = new(new InMemoryContentBaselines());

    /// <summary>
    /// Gets or sets where download receipts are recorded. With a log, a revision keeps the file it replaces under a
    /// hidden name until the receipt is settled; without one, the replaced file is removed at commit.
    /// </summary>
    public ILocalCommitLog? CommitLog { get; set; }

    /// <summary>Gets or sets the gate every directory listing passes before it is read, which paces whole reads by the machine's pressure.</summary>
    public ListingGate? ListingGate { get; set; }

    /// <summary>Runs after a directory listing is read and before the root's mount is checked again, for tests that change the mount there.</summary>
    internal Action? AfterListingRead { get; set; }

    /// <summary>Raised with the parent identity, name, identity and kind of every object the client describes.</summary>
    internal event Action<long, string, long, bool>? Observed;

    /// <summary>
    /// Raised with a directory's identity once a listing of it has described every child it returns, so the watcher knows
    /// which directories' children it has seen in full.
    /// </summary>
    internal event Action<long>? Listed;

    /// <summary>
    /// Raised with a directory's identity once a listing has read every entry in it, whether or not the listing is then
    /// refused for entries it cannot represent, so the watcher knows in which directories it has seen every name a listing
    /// found.
    /// </summary>
    internal event Action<long>? ReadThrough;

    /// <summary>The root's recovery area, which receives local objects instead of their deletion.</summary>
    public RecoveryArea Recovery { get; }

    internal long RootId => _binding.RootNodeId;

    /// <summary>
    /// Records the mount the registered root is reached through now as the one work is verified on. From then on every
    /// request is refused while the root is reached through any other mount, until a mount is pinned again.
    /// </summary>
    /// <exception cref="FileSystemClientException{TId}">The root path does not lead to the registered storage.</exception>
    /// <exception cref="IOException">The root could not be opened or its status read, or the kernel gives no mount identifier it never reuses.</exception>
    public MountInstance PinMount() => Root.PinMount();

    /// <summary>
    /// Proves whether the root path still leads to the registered storage, whether that storage can be told apart from
    /// every other mounted file system, and whether it is still reached through the pinned mount, changing nothing.
    /// </summary>
    public RootCheck CheckRoot() => Root.CheckRoot();

    /// <summary>
    /// Gets how many times the root was found not to be the registered storage on the mount work was verified on, by a
    /// check or by a request refused for it.
    /// </summary>
    public long StorageRefusals => Root.StorageRefusals;

    /// <summary>
    /// Every regular file at or beneath a path, with its identity, size and SHA-1, read through the verified root. A path
    /// that does not exist yields nothing; symlinks and special files are skipped.
    /// </summary>
    public IReadOnlyList<LocalFileState> DescribeFiles(string relativePath) => Root.DescribeFiles(relativePath);

    /// <summary>Whether anything lies at a path beneath the root, read without opening or hashing any file.</summary>
    public bool Holds(string relativePath) => Root.Holds(relativePath);

    public void Connect(string syncRootPath, IFileHydrationDemandHandler<long> fileHydrationDemandHandler)
    {
        // The root is fixed by the binding and verified on every request, so connecting holds nothing open.
    }

    public Task DisconnectAsync() => Task.CompletedTask;

    /// <remarks>
    /// The root's own information is answered from its registration without touching storage, as the rooted decorator
    /// of Proton's Windows client does; every request that reads or changes anything under the root verifies the storage first.
    /// </remarks>
    public Task<NodeInfo<long>> GetInfoAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        if (IsRoot(info))
        {
            return Task.FromResult(NodeInfo<long>.Directory().WithId(RootId).WithName(string.Empty).WithRoot(_rootInfo));
        }

        return Run(info.Id, () =>
        {
            using var root = Root.OpenRoot();
            using var located = Locate(root, info);
            return ToInfo(located);
        }, cancellationToken);
    }

    public async IAsyncEnumerable<NodeInfo<long>> EnumerateAsync(NodeInfo<long> info, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        if (info.IsEmpty)
        {
            yield return NodeInfo<long>.Directory()
                .WithId(RootId)
                .WithName(_rootInfo.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .WithRoot(_rootInfo);
            yield break;
        }

        if (ListingGate is { } gate)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        // The whole listing is read before anything is returned, so a directory that fails part-way reports nothing
        // rather than a partial listing whose missing entries would read as deletions. A listing read while the root's
        // mount changed fails whole for the same reason.
        var children = ConfinedRoot.Guarded(info.Id, () =>
        {
            var read = ReadChildren(info, cancellationToken);
            AfterListingRead?.Invoke();
            Root.OpenRoot().Dispose();
            return read;
        });
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return child;
        }
    }

    public Task<NodeInfo<long>> CreateDirectoryAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        return Run(info.ParentId, () =>
        {
            using var root = Root.OpenRoot();
            var (parentPath, name) = SplitForCreation(info);
            using var parent = Root.OpenParent(root, parentPath, info.ParentId);
            try
            {
                Linux.MakeDirectory(parent.Handle, name, FilePermissions.ForNewFolder(parent.Handle));
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
            {
                throw ConfinedRoot.Failure(FileSystemErrorCode.DuplicateName, default, "This folder already contains an item with this name", exception);
            }

            Linux.Sync(parent.Handle);
            using var created = Root.OpenChild(root, parent, parentPath, name, expectedId: default, expectDirectory: true, ownsParent: false);
            return ToInfo(created);
        }, cancellationToken);
    }

    public Task<IDestinationRevision<long>> CreateFileAsync(
        NodeInfo<long> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        return Run<IDestinationRevision<long>>(info.ParentId, () =>
        {
            using var root = Root.OpenRoot();
            var (parentPath, name) = SplitForCreation(info);
            var parent = Root.OpenParent(root, parentPath, info.ParentId);
            try
            {
                var relativePath = parentPath.Length == 0 ? name : $"{parentPath}/{name}";
                var adopting = Adoption.IsHeld(relativePath);
                if (ConfinedRoot.EntryExists(parent.Handle, name) && !adopting)
                {
                    throw ConfinedRoot.Failure(FileSystemErrorCode.DuplicateName, default, "This folder already contains an item with this name");
                }

                return LocalDestinationRevision.Begin(
                    this, parent, name, TempName(name, tempFileName), original: null, backupRequested: false, info.LastWriteTimeUtc, info, adopting);
            }
            catch
            {
                parent.Dispose();
                throw;
            }
        }, cancellationToken);
    }

    public Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        return Run<ISourceRevision>(info.Id, () =>
        {
            using var root = Root.OpenRoot();
            using var located = Locate(root, info);
            ThrowIfMetadataMismatch(info, located);

            // The bytes read next stand for the file from here on, so every later write to it has to be one that is stamped,
            // and stamped differently from the status they are compared with.
            Content.WaitPastStamp(located.Stat);
            Linux.WriteBack(located.Handle);
            return new LocalSourceRevision(located.DetachHandle(), located.Stat, Content, located.ObjectId, Root.IsOnPinnedMount);
        }, cancellationToken);
    }

    public Task<IDestinationRevision<long>> CreateRevisionAsync(
        NodeInfo<long> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        return Run<IDestinationRevision<long>>(info.Id, () =>
        {
            using var root = Root.OpenRoot();
            using var located = Locate(root, info);
            if (located.Stat.IsDirectory)
            {
                throw ConfinedRoot.Failure(FileSystemErrorCode.MetadataMismatch, info.Id, "A file version was requested for a folder");
            }

            // This request replaces what the file holds, so it is judged by the file as it stands and not as it was last
            // described: a write since then that put the size and the date back shows only in the status change time. A
            // file whose status change time has not moved is not read.
            Content.Observe(located.ObjectId, located.Stat, located.Handle);
            ThrowIfMetadataMismatch(info, located);

            // The commit refuses a file whose version moved while the download ran, which only a stamped write can move.
            Linux.WriteBack(located.Handle);
            var original = new OriginalFile(located.Id, located.ObjectId, located.Stat.Version, located.Stat.ContentVersion);

            // The engine marks an overwrite that must keep the previous local bytes with the Archive attribute.
            var backupRequested = info.Attributes.HasFlag(FileAttributes.Archive);
            return LocalDestinationRevision.Begin(
                this, located.DetachParent(), located.Name, TempName(located.Name, tempFileName), original, backupRequested, lastWriteTime, info, adoptExisting: false);
        }, cancellationToken);
    }

    public Task MoveAsync(NodeInfo<long> info, NodeInfo<long> destinationInfo, CancellationToken cancellationToken)
    {
        return Run(info.Id, () =>
        {
            using var root = Root.OpenRoot();
            using var source = Locate(root, info);
            ThrowIfMetadataMismatch(info, source);
            if (source.IsRoot)
            {
                throw ConfinedRoot.Failure(FileSystemErrorCode.UnauthorizedAccess, info.Id, "The synced folder itself can't be moved");
            }

            long parentId;
            string newName;
            if (string.IsNullOrEmpty(destinationInfo.Path))
            {
                newName = ConfinedRoot.ValidateName(destinationInfo.Name);
                parentId = source.Parent!.Id;
                RenameInto(source, source.Parent!, newName);
            }
            else
            {
                (var parentPath, newName) = SplitForCreation(destinationInfo);
                using var destinationParent = Root.OpenParent(root, parentPath, destinationInfo.ParentId);
                parentId = destinationParent.Id;
                RenameInto(source, destinationParent, newName);
                Linux.Sync(destinationParent.Handle);
            }

            Linux.Sync(source.Parent!.Handle);

            // The engine knows the object at its new name from its own request, so the watcher is told as a listing tells
            // it, and a listing made before the watcher reads the rename never takes the name for one the engine cannot know.
            Observed?.Invoke(parentId, newName, source.Id, source.Stat.IsDirectory);
            return true;
        }, cancellationToken);
    }

    /// <remarks><paramref name="destinationInfo"/> describes the folder the objects move into.</remarks>
    public async Task MoveAsync(IReadOnlyList<NodeInfo<long>> sourceNodes, NodeInfo<long> destinationInfo, CancellationToken cancellationToken)
    {
        foreach (var source in sourceNodes)
        {
            var destination = NodeInfo<long>.File()
                .WithParentId(destinationInfo.Id)
                .WithName(source.Name)
                .WithPath(string.IsNullOrEmpty(destinationInfo.Path) ? source.Name : $"{destinationInfo.Path}/{source.Name}");
            await MoveAsync(source, destination, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Moves the object, with all its descendants, into the root's recovery area instead of deleting it.</summary>
    public Task DeleteAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        return Run(info.Id, () =>
        {
            using var root = Root.OpenRoot();
            using var located = Locate(root, info);
            ThrowIfMetadataMismatch(info, located);
            if (located.IsRoot)
            {
                throw ConfinedRoot.Failure(FileSystemErrorCode.UnauthorizedAccess, info.Id, "The synced folder itself can't be deleted");
            }

            var size = Root.SizeOf(root, located);
            var manifest = new RecoveryManifest(
                located.RelativePath,
                located.ObjectId,
                located.Stat.IsDirectory,
                size,
                located.Stat.ModifiedUtc,
                Recovery.UtcNow,
                RecoveryReason.EngineDeletion);
            Recovery.PreserveWithinBudget(root.Handle, located.Parent!.Handle, located.Name, manifest, info.Id);
            return true;
        }, cancellationToken);
    }

    /// <summary>Refused: local objects are only ever moved into the recovery area, never purged by synchronisation.</summary>
    public Task DeletePermanentlyAsync(NodeInfo<long> info, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Local items are moved to kept copies. They aren't permanently deleted.");

    /// <summary>Refused: a local file has no revisions of its own.</summary>
    public Task DeleteRevisionAsync(NodeInfo<long> info, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Local files have no version history.");

    public void SetInSyncState(NodeInfo<long> info)
    {
        // Every local file is fully present, so there is no in-sync marker to set.
    }

    public Task HydrateFileAsync(NodeInfo<long> info, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Moves the object at a path into the recovery area with the given reason and returns its path there, or returns
    /// null when nothing is at the path.
    /// </summary>
    public string? Preserve(string relativePath, RecoveryReason reason)
    {
        return ConfinedRoot.Guarded(default, () =>
        {
            using var root = Root.OpenRoot();
            var path = ConfinedRoot.RelativePath(relativePath, default);
            var (parentPath, name) = ConfinedRoot.Split(path);
            using var parent = Root.OpenDirectoryPath(root, parentPath, default);
            Located target;
            try
            {
                target = Root.OpenChild(root, parent, parentPath, name, expectedId: default, expectDirectory: null, ownsParent: false);
            }
            catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.PathNotFound)
            {
                return null;
            }

            using (target)
            {
                var size = Root.SizeOf(root, target);
                var manifest = new RecoveryManifest(
                    path,
                    target.ObjectId,
                    target.Stat.IsDirectory,
                    size,
                    target.Stat.ModifiedUtc,
                    Recovery.UtcNow,
                    reason);
                return Recovery.PreserveWithinBudget(root.Handle, parent.Handle, name, manifest, target.Id);
            }
        });
    }

    /// <summary>
    /// Whether another process has a regular file open for writing, read by taking a read lease on it and releasing it at
    /// once. Null where the lease cannot answer: a file this user does not own, an object that is not a regular file, or
    /// one gone or replaced while it was opened. The object is stated before it is opened, so a device or a pipe is never
    /// opened by this probe.
    /// </summary>
    internal bool? OpenForWriting(string parentPath, long parentId, string name)
    {
        try
        {
            using var root = Root.OpenRoot();
            using var parent = parentPath.Length == 0 ? Located.ForRoot(root, RootId) : Root.OpenDirectoryPath(root, parentPath, parentId);
            var nameBytes = Encoding.UTF8.GetBytes(name);
            var before = Linux.StatEntry(parent.Handle, nameBytes);
            if (!before.IsRegularFile)
            {
                return null;
            }

            using var file = Linux.OpenEntry(parent.Handle, nameBytes, Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined);
            if (Linux.Stat(file).Inode != before.Inode)
            {
                return null;
            }

            if (!Linux.TryReadLease(file))
            {
                return true;
            }

            Linux.ReleaseLease(file);
            return false;
        }
        catch (Exception exception) when (exception is LinuxCallException or FileSystemClientException<long>)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads one directory entry through the verified root for the watcher: the engine's view of the object, or why
    /// there is none to give.
    /// </summary>
    /// <param name="parentPath">The directory's path relative to the root, empty for the root itself.</param>
    /// <param name="parentId">The identity the watcher holds for the directory, which must still be at its path.</param>
    /// <param name="name">The entry's name in that directory.</param>
    /// <param name="written">The watcher saw a write to the entry, so a file's content stamp advances first.</param>
    internal EntryReading ReadEntry(string parentPath, long parentId, string name, bool written)
    {
        using var root = Root.OpenRoot();
        Located parent;
        try
        {
            parent = parentPath.Length == 0 ? Located.ForRoot(root, RootId) : Root.OpenDirectoryPath(root, parentPath, parentId);
        }
        catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.DirectoryNotFound)
        {
            return EntryReading.ParentMoved;
        }
        catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.LocalStorageError)
        {
            return EntryReading.NeedsListing;
        }

        using (parent)
        {
            if (parent.Id != parentId)
            {
                return EntryReading.ParentMoved;
            }

            var relativePath = parentPath.Length == 0 ? name : $"{parentPath}/{name}";
            if (Adoption.IsHeld(relativePath))
            {
                return EntryReading.Withheld;
            }

            try
            {
                using var located = RefusedOpen?.Invoke(relativePath) is { } refused
                    ? throw new LinuxCallException("openat2", refused)
                    : Root.OpenChild(root, parent, parentPath, name, expectedId: default, expectDirectory: null, ownsParent: false);
                // A new name of a file already described reads as a write to a new file, and nothing was written, so a file
                // with several names is left to the comparison its description makes.
                if (written && located.Stat is { IsRegularFile: true, LinkCount: 1 })
                {
                    Content.Advance(located.ObjectId, located.Stat);
                }

                // A change the watcher reports reads no listing, so the report of a name the engine ignores is kept
                // current here as well.
                if (NameGap(parentPath.Length == 0, name, located.Stat.IsDirectory) is { } nameGap)
                {
                    Coverage.Record(relativePath, nameGap);
                }
                else
                {
                    Coverage.Forget(relativePath);
                }

                return EntryReading.Present(ToInfo(located), located.ObjectId);
            }
            catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.PathNotFound)
            {
                Coverage.Forget(relativePath);
                return EntryReading.Absent;
            }
            catch (FileSystemClientException<long> exception) when (exception.ErrorCode is FileSystemErrorCode.LocalStorageError or FileSystemErrorCode.SharingViolation)
            {
                return EntryReading.NeedsListing;
            }
            catch (LinuxCallException exception) when (exception.Errno is Linux.EACCES or Linux.EPERM)
            {
                return EntryReading.NeedsListing;
            }
        }
    }

    /// <summary>
    /// Opens a directory and every directory beneath it that a listing would descend into, for watching, each before the
    /// directories inside it. Each handle is valid only until the enumeration moves on. A directory's names are read only
    /// then, so where the caller has placed its watch by that moment, a directory created inside it is met by the walk or
    /// raises an event.
    /// </summary>
    /// <remarks>
    /// A directory stays open only while the directories inside it are walked, so the walk holds one handle for each level
    /// it has descended, never one for each directory it has found: a folder of forty thousand folders costs as many
    /// descriptors as a folder of one. A directory that is gone, replaced or unreadable by the time it is opened is passed
    /// over, since its parent's watch reports the change and a listing reports what cannot be read; any other failure to
    /// open one, such as running out of descriptors, ends the walk with the failure, so a root is never taken to be
    /// watched whole when part of it was never reached.
    /// </remarks>
    /// <param name="startPath">The directory to start from; empty for the root.</param>
    /// <param name="startId">The identity the directory must have; ignored for the root.</param>
    internal IEnumerable<WatchedDirectory> Directories(string startPath, long startId)
    {
        var root = Root.OpenRoot();
        var open = new Stack<(Located Directory, List<byte[]>? Names)>();
        var next = new Stack<int>();
        try
        {
            Located start;
            if (startPath.Length == 0)
            {
                start = Located.ForRoot(root, RootId);
            }
            else
            {
                start = Root.OpenDirectoryPath(root, startPath, startId);
                if (start.Id != startId)
                {
                    start.Dispose();
                    yield break;
                }
            }

            open.Push((start, null));
            next.Push(0);
            yield return new WatchedDirectory(start.RelativePath, start.Id, start.ParentId, start.Name, start.Handle);
            while (open.TryPeek(out var current))
            {
                if (current.Names is not { } names)
                {
                    names = Linux.ReadDirectory(current.Directory.Handle);
                    open.Pop();
                    open.Push((current.Directory, names));
                }

                var index = next.Pop();
                if (index == names.Count)
                {
                    open.Pop().Directory.Dispose();
                    continue;
                }

                next.Push(index + 1);
                if (OpenChildDirectory(root, current.Directory, names[index]) is not { } child)
                {
                    continue;
                }

                open.Push((child, null));
                next.Push(0);
                yield return new WatchedDirectory(child.RelativePath, child.Id, child.ParentId, child.Name, child.Handle);
            }
        }
        finally
        {
            while (open.TryPop(out var left))
            {
                left.Directory.Dispose();
            }

            root.Dispose();
        }
    }

    /// <summary>
    /// Opens a directory entry for the walk, or returns null when the entry is not a directory a listing would descend
    /// into, or is gone, replaced or unreadable since it was listed.
    /// </summary>
    private Located? OpenChildDirectory(VerifiedRoot root, Located directory, byte[] nameBytes)
    {
        string name;
        try
        {
            name = ConfinedRoot.StrictUtf8.GetString(nameBytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        if (directory.IsRoot && name.Equals(RecoveryArea.FolderName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        StatxBuffer entry;
        try
        {
            entry = Linux.StatEntry(directory.Handle, nameBytes);
        }
        catch (LinuxCallException exception) when (exception.Errno is Linux.ENOENT or Linux.ENOTDIR or Linux.EACCES)
        {
            return null;
        }

        if (!entry.IsDirectory || entry.Device != root.Device)
        {
            return null;
        }

        try
        {
            return Root.OpenChild(root, directory, directory.RelativePath, name, expectedId: default, expectDirectory: true, ownsParent: false);
        }
        catch (Exception exception) when (exception is FileSystemClientException<long> or LinuxCallException { Errno: Linux.ENOTDIR or Linux.EACCES })
        {
            return null;
        }
    }

    /// <summary>Resolves the object an engine request names, checking its identity and type.</summary>
    internal Located Locate(VerifiedRoot root, NodeInfo<long> info)
    {
        var path = ConfinedRoot.RelativePath(info.Path, info.Id);
        if (path.Length == 0)
        {
            if (info.Id != default && info.Id != RootId)
            {
                throw ConfinedRoot.Failure(FileSystemErrorCode.IdentityMismatch, info.Id, "The synced folder has changed since it was checked");
            }

            return Located.ForRoot(root, RootId);
        }

        if (Adoption.IsHeld(path))
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.PathNotFound, info.Id, "This file is waiting to be compared during the folder's first sync");
        }

        var (parentPath, name) = ConfinedRoot.Split(path);
        var parent = Root.OpenDirectoryPath(root, parentPath, info.Id);
        try
        {
            return Root.OpenChild(root, parent, parentPath, name, info.Id, info.Attributes.HasFlag(FileAttributes.Directory), ownsParent: true);
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    internal NodeInfo<long> ToInfo(Located located) =>
        ToInfo(located.Name, located.RelativePath, located.ParentId, located.Id, located.ObjectId, located.Stat, located.Handle);

    /// <summary>The engine's view of an opened object, reported to the watcher's map as observed when it has a name.</summary>
    /// <param name="name">The object's name, empty for the root.</param>
    /// <param name="relativePath">The object's path relative to the root.</param>
    /// <param name="parentId">The identity of the directory holding it.</param>
    /// <param name="id">The identity the engine knows the object by.</param>
    /// <param name="objectId">The object's own identity, under which a file's content baseline is kept.</param>
    /// <param name="stat">The object's status as just read through <paramref name="handle"/>.</param>
    /// <param name="handle">
    /// An open handle on the object; for a file, its dirty pages are written back before a baseline is stored, and its
    /// content is read when it has to be compared with its baseline.
    /// </param>
    private NodeInfo<long> ToInfo(string name, string relativePath, long parentId, long id, long objectId, StatxBuffer stat, SafeFileHandle handle)
    {
        var info = stat.IsDirectory
            ? NodeInfo<long>.Directory()
            : NodeInfo<long>.File().WithAttributes(FileAttributes.Normal).WithSize((long)stat.Size);

        if (name.Length > 0)
        {
            Observed?.Invoke(parentId, name, id, stat.IsDirectory);
        }

        return info
            .WithId(id)
            .WithParentId(parentId)
            .WithRoot(_rootInfo)
            .WithPath(relativePath)
            .WithName(name)
            .WithLastWriteTimeUtc(stat.ModifiedUtc)
            .WithRevisionId(stat.IsDirectory ? null : Content.Observe(objectId, stat, handle));
    }

    /// <summary>
    /// Runs a request on the calling thread and returns its outcome as a task, so a failure or cancellation reaches the
    /// caller through the task rather than as an exception from the call itself.
    /// </summary>
    private static Task<T> Run<T>(long objectId, Func<T> request, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        try
        {
            return Task.FromResult(ConfinedRoot.Guarded(objectId, request));
        }
        catch (Exception exception)
        {
            return Task.FromException<T>(exception);
        }
    }

    internal void ThrowIfMetadataMismatch(NodeInfo<long> expected, Located actual)
    {
        if (!actual.Stat.IsDirectory && expected.RevisionId is { } revision && revision != Content.Current(actual.ObjectId, actual.Stat))
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.MetadataMismatch, expected.Id, "The file's contents changed since it was checked");
        }

        if (expected.LastWriteTimeUtc != default && expected.LastWriteTimeUtc != actual.Stat.ModifiedUtc)
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.MetadataMismatch, expected.Id, "The file's last-modified time changed since it was checked");
        }

        if (!actual.Stat.IsDirectory && expected.Size >= 0 && (long)actual.Stat.Size != expected.Size)
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.MetadataMismatch, expected.Id, "The file's size changed since it was checked");
        }
    }

    private bool IsRoot(NodeInfo<long> info) =>
        (info.Id == default && string.IsNullOrEmpty(info.Path) && info.Root is not null) || (info.Id != default && info.Id == RootId);

    /// <summary>
    /// The name a download is written under before it is published: the engine's when Linux can hold it, and otherwise one
    /// this client forms from the same pattern, fitted within the bytes a name may hold. The temporary name is this
    /// client's own and is recorded before anything is written to it, so nothing reads the original name back from it.
    /// </summary>
    private static string TempName(string name, string? requested) =>
        !string.IsNullOrEmpty(requested) && ConfinedRoot.IsValidName(requested)
            ? requested
            : ConfinedRoot.ValidateName(new FittedNameFactory<long>(TempFileNamePattern).GetName(FileNode(name)));

    /// <summary>
    /// The gap an entry's name alone makes, or null: one of the engine's own folder names at the top of the root, or a
    /// name it takes for another program's temporary file anywhere, the client's own download names excepted.
    /// </summary>
    private CoverageGapKind? NameGap(bool atTop, string name, bool isDirectory) =>
        atTop && ReservedTopLevelNames.Contains(name, StringComparer.OrdinalIgnoreCase) ? CoverageGapKind.ReservedName
        : IgnoredNames.IsTemporary(name, isDirectory) && !IgnoredNames.IsOwnTemporary(name) ? CoverageGapKind.TemporaryName
        : null;

    /// <summary>A file model carrying only the name, which is all the name factories read besides the type.</summary>
    internal static FileSystemNodeModel<long> FileNode(string name) => new() { Type = NodeType.File, Id = 1, Name = name };

    private static (string Parent, string Name) SplitForCreation(NodeInfo<long> info)
    {
        var path = ConfinedRoot.RelativePath(info.Path, info.ParentId);
        if (path.Length == 0)
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.InvalidName, default, "Choose a location inside the synced folder for the new item");
        }

        var (parent, name) = ConfinedRoot.Split(path);
        if (!string.IsNullOrEmpty(info.Name) && info.Name != name)
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.InvalidName, default, "The name doesn't match the last part of the path");
        }

        if (parent.Length == 0 && name.Equals(RecoveryArea.FolderName, StringComparison.OrdinalIgnoreCase))
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.InvalidName, default, "This name is reserved for kept copies");
        }

        return (parent, ConfinedRoot.ValidateName(name));
    }

    private static void RenameInto(Located source, Located destinationParent, string newName)
    {
        if (destinationParent.IsRoot && newName.Equals(RecoveryArea.FolderName, StringComparison.OrdinalIgnoreCase))
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.InvalidName, source.Id, "This name is reserved for kept copies");
        }

        try
        {
            Linux.Rename(source.Parent!.Handle, source.Name, destinationParent.Handle, newName, Linux.RenameNoReplace);
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
        {
            throw ConfinedRoot.Failure(FileSystemErrorCode.DuplicateName, source.Id, "An item already uses this new name", exception);
        }
    }

    private List<NodeInfo<long>> ReadChildren(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        using var root = Root.OpenRoot();
        var path = ConfinedRoot.RelativePath(info.Path, info.Id);
        using var directory = path.Length == 0 && (info.Id == default || info.Id == RootId)
            ? Located.ForRoot(root, RootId)
            : Locate(root, info.Copy().WithAttributes(FileAttributes.Directory));

        Coverage.ClearDirectory(path);
        var children = new List<NodeInfo<long>>();
        var gaps = new List<(string Path, CoverageGapKind Kind)>();

        var entries = new List<(byte[] Bytes, string Name)>();
        foreach (var nameBytes in Linux.ReadDirectory(directory.Handle))
        {
            try
            {
                entries.Add((nameBytes, ConfinedRoot.StrictUtf8.GetString(nameBytes)));
            }
            catch (DecoderFallbackException)
            {
                gaps.Add((Combine(path, Encoding.UTF8.GetString(nameBytes)), CoverageGapKind.InvalidName));
            }
        }

        var listedNames = entries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);

        // The same comparison the engine's trees use for child names.
        var caseCollisions = entries
            .GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(entry => entry.Name))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var (nameBytes, name) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (caseCollisions.Contains(name))
            {
                gaps.Add((Combine(path, name), CoverageGapKind.CaseCollision));
                continue;
            }

            var childPath = Combine(path, name);
            if (directory.IsRoot && name.Equals(RecoveryArea.FolderName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }


            StatxBuffer entry;
            try
            {
                entry = Linux.StatEntry(directory.Handle, nameBytes);
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
            {
                continue;
            }
            catch (LinuxCallException exception) when (exception.Errno is Linux.EACCES or Linux.EPERM)
            {
                gaps.Add((childPath, CoverageGapKind.Unreadable));
                continue;
            }

            if (!entry.IsDirectory && !entry.IsRegularFile)
            {
                // Never synchronisable, and a new inode, so no object the engine knows can be behind it.
                Coverage.Record(childPath, CoverageGapKind.UnsupportedObject);
                continue;
            }

            // The engine ignores these names itself and keeps no state for them, so the listing carries them unchanged
            // and only the report says why they stay unsynchronised.
            if (NameGap(directory.IsRoot, name, entry.IsDirectory) is { } nameGap)
            {
                Coverage.Record(childPath, nameGap);
            }

            if (entry.IsDirectory && entry.Device != root.Device)
            {
                gaps.Add((childPath, CoverageGapKind.MountBoundary));
                continue;
            }

            if (entry.IsRegularFile && Adoption.IsHeld(childPath))
            {
                continue;
            }

            if (entry.IsRegularFile && (MayBeForming is { } mayBeForming
                ? mayBeForming(directory.Id, name, entry.HasBirthTime ? entry.CreatedUtc : null, sibling => listedNames.Contains(sibling) && MayBeFile(directory.Handle, sibling), () => ReadIdentity(directory, name, entry))
                : Forming.IsHeld(directory.Id, name)))
            {
                continue;
            }

            SafeFileHandle handle;
            try
            {
                handle = RefusedOpen?.Invoke(childPath) is { } refused
                    ? throw new LinuxCallException("openat2", refused)
                    : Root.OpenEntry(directory.Handle, name, entry, expectedId: default);
            }
            catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.PathNotFound)
            {
                continue;
            }
            catch (LinuxCallException exception) when (exception.Errno is Linux.EACCES or Linux.EPERM)
            {
                if (!Excluded(childPath, entry.IsDirectory))
                {
                    gaps.Add((childPath, CoverageGapKind.Unreadable));
                }

                continue;
            }

            using (handle)
            {
                var opened = Linux.Stat(handle);
                if (opened.Inode != entry.Inode || !ConfinedRoot.TryIdentity(handle, opened, out var objectId))
                {
                    throw ConfinedRoot.Failure(FileSystemErrorCode.SharingViolation, info.Id, "An item changed while the folder was being read");
                }

                children.Add(ToInfo(name, childPath, directory.Id, ConfinedRoot.IdentityAt(directory.Id, name, objectId, opened), objectId, opened, handle));
            }
        }

        ReadThrough?.Invoke(directory.Id);
        if (gaps.Count > 0)
        {
            foreach (var (gapPath, kind) in gaps)
            {
                Coverage.Record(gapPath, kind);
            }

            Interlocked.Increment(ref _listingsHeld);
            var code = gaps.All(gap => gap.Kind == CoverageGapKind.Unreadable) ? FileSystemErrorCode.UnauthorizedAccess : FileSystemErrorCode.LocalStorageError;
            throw ConfinedRoot.Failure(code, directory.Id, $"This folder contains {(gaps.Count == 1 ? "1 item" : $"{gaps.Count} items")} the app can't handle. The last saved folder listing was kept unchanged");
        }

        Interlocked.Increment(ref _listingsCompleted);
        Listed?.Invoke(directory.Id);
        return children;

        static string Combine(string parent, string name) => parent.Length == 0 ? name : $"{parent}/{name}";
    }

    /// <summary>
    /// Whether a name a listing read may be a file's, which it may unless its status shows a directory. One gone since then,
    /// or whose status cannot be read, may have been: a file left out for it is read again at the watcher's next drain.
    /// </summary>
    private static bool MayBeFile(SafeFileHandle directory, string name)
    {
        try
        {
            return !Linux.StatEntry(directory, Encoding.UTF8.GetBytes(name)).IsDirectory;
        }
        catch (LinuxCallException)
        {
            return true;
        }
    }

    /// <summary>The identity a listing gives the file it found at a name, or null when it is gone, replaced or refused since it was stated.</summary>
    private long? ReadIdentity(Located directory, string name, StatxBuffer entry)
    {
        try
        {
            using var handle = Root.OpenEntry(directory.Handle, name, entry, expectedId: default);
            var opened = Linux.Stat(handle);
            return opened.Inode == entry.Inode && ConfinedRoot.TryIdentity(handle, opened, out var objectId)
                ? ConfinedRoot.IdentityAt(directory.Id, name, objectId, opened)
                : null;
        }
        catch (Exception exception) when (exception is LinuxCallException or FileSystemClientException<long>)
        {
            return null;
        }
    }
}

/// <summary>What the watcher learned from reading one directory entry.</summary>
/// <param name="Kind">What is at the name.</param>
/// <param name="Info">For an object present there, the engine's view of it.</param>
/// <param name="ObjectId">For an object present there, its own identity, which every name of a file shares.</param>
internal sealed record EntryReading(EntryReadingKind Kind, NodeInfo<long>? Info, long ObjectId = default)
{
    public static readonly EntryReading Absent = new(EntryReadingKind.Absent, null);
    public static readonly EntryReading ParentMoved = new(EntryReadingKind.ParentMoved, null);
    public static readonly EntryReading NeedsListing = new(EntryReadingKind.NeedsListing, null);
    public static readonly EntryReading Withheld = new(EntryReadingKind.Withheld, null);

    public static EntryReading Present(NodeInfo<long> info, long objectId) => new(EntryReadingKind.Present, info, objectId);
}

internal enum EntryReadingKind
{
    /// <summary>A file or directory the engine can be told about.</summary>
    Present,

    /// <summary>Nothing the engine could know is at the name.</summary>
    Absent,

    /// <summary>The directory is no longer at the path the watcher holds for it.</summary>
    ParentMoved,

    /// <summary>The entry needs the hold rules of a full listing: a mount point, an open refused for want of permission or a race while opening.</summary>
    NeedsListing,

    /// <summary>The entry is held back from the engine while a new root's first synchronisation runs.</summary>
    Withheld,
}

/// <summary>A directory opened for watching; the parent is unknown (default) for the walk's starting directory.</summary>
internal readonly record struct WatchedDirectory(string RelativePath, long Id, long ParentId, string Name, SafeFileHandle Handle);

/// <summary>A regular file under a root, as it was when read.</summary>
/// <param name="RelativePath">Its path relative to the root.</param>
/// <param name="NameId">
/// The identity of this one name of it, which the engine holds it under if it had others when it was last described,
/// whatever number it has now.
/// </param>
/// <param name="ObjectId">
/// The file's own identity, which every name of it shares and which it keeps when it moves into the recovery area. The
/// engine holds it under this one if it had a single name when it was last described.
/// </param>
/// <param name="LinkCount">How many names it has, wherever they are.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Sha1">The SHA-1 of its content.</param>
public sealed record LocalFileState(string RelativePath, long NameId, long ObjectId, uint LinkCount, long Size, ReadOnlyMemory<byte> Sha1);
