using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;

namespace DriveLinux.Testing;

/// <summary>What the configured root path currently leads to.</summary>
public enum RootCondition
{
    /// <summary>The expected storage is present at the root path.</summary>
    Available,

    /// <summary>Nothing exists at the root path.</summary>
    Absent,

    /// <summary>The root path is an empty directory belonging to the parent file system, as after an unmount.</summary>
    EmptyMountpoint,

    /// <summary>Different storage, with its own content, is mounted at the root path.</summary>
    ForeignStorage,
}

/// <summary>
/// File system client over a <see cref="SyntheticTree{TId}"/> implementing the documented
/// <see cref="IFileSystemClient{TId}"/> contract, including its identity and metadata error codes.
/// </summary>
/// <remarks>
/// A request for the root's own information is answered from the configured root identity without touching
/// storage, matching the rooted decorator of Proton's Windows client; enumerating the root reads whatever storage is at its path.
/// Every mutation is appended to <see cref="Effects"/> before any injected response loss, so the effect log
/// reflects what actually changed rather than what the caller was told.
/// </remarks>
public sealed class SyntheticFileSystemClient<TId> : IFileSystemClient<TId>
    where TId : IEquatable<TId>
{
    private readonly SyntheticTree<TId> _tree;

    // The engine runs several transfers at once; every read-modify sequence on either tree holds this lock.
    private readonly object _gate = new();
    private readonly bool _readsExposeContentStream;
    private readonly bool _writesVerifyChecksum;
    private readonly bool _deletionMovesToTrash;

    public SyntheticFileSystemClient(
        string replica,
        SyntheticTree<TId> tree,
        RootInfo<TId> rootInfo,
        bool readsExposeContentStream,
        bool writesVerifyChecksum,
        bool deletionMovesToTrash)
    {
        Replica = replica;
        _tree = tree;
        RootInfo = rootInfo;
        _readsExposeContentStream = readsExposeContentStream;
        _writesVerifyChecksum = writesVerifyChecksum;
        _deletionMovesToTrash = deletionMovesToTrash;
    }

    public string Replica { get; }

    /// <summary>
    /// Gets or sets where each change this client commits is reported, as the entry the replica's own change feed would
    /// carry, so a remote that reports a client's own changes back to it, as Proton's volume feed does, can be modelled.
    /// </summary>
    public Action<EventLogEntry<TId>>? Echo { get; set; }

    public RootInfo<TId> RootInfo { get; set; }

    public RootCondition Condition { get; set; } = RootCondition.Available;

    /// <summary>Gets or sets the tree visible at the root path while <see cref="Condition"/> is a mountpoint condition.</summary>
    public SyntheticTree<TId>? Mountpoint { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the client confirms that the object at a path is the identity the caller
    /// expects. A client that does not resolves everything by path, which is how a naive port reads a mountpoint.
    /// </summary>
    public bool VerifiesIdentity { get; set; } = true;

    /// <summary>Gets or sets a hook deciding, per operation and relative path, whether to drop the response after committing.</summary>
    public Func<string, string, bool>? LoseResponseAfterCommit { get; set; }

    /// <summary>
    /// Gets or sets whether a lookup or read by identity still finds a node in Trash, as a service may serve a trashed
    /// node's metadata and content to anyone holding its identity. Off, a trashed node is not found.
    /// </summary>
    public bool ServesTrashedNodes { get; set; }

    /// <summary>
    /// Gets or sets whether a listing reports each child's path from the root. Off, children carry their identity and
    /// name only, as Proton's listing does, so nothing may rely on a listed node's path.
    /// </summary>
    public bool ListingReportsPaths { get; set; } = true;

    /// <summary>
    /// Gets or sets which files, by name, are reported with no size, as Proton reports a native document, whose revision
    /// states none. Null reports every file's size. Every file is reported with its stored size, which here is its content's
    /// length, so the engine holds an unsized file at that size as it holds one Proton lists.
    /// </summary>
    public Func<string, bool>? ReportsNoSizeFor { get; set; }

    /// <summary>
    /// Gets or sets which files, by name, refuse a new revision holding bytes as read-only files and take an empty one as
    /// the file unchanged, sending nothing, as the remote client does for a Proton-native document. Null takes every
    /// revision.
    /// </summary>
    public Func<string, bool>? RefusesRevisionsOf { get; set; }

    /// <summary>
    /// Gets or sets whether an upload commits as soon as its content is written, as the SDK's uploader commits a revision
    /// during the transfer, rather than when it is finished, as the local adapter publishes a download.
    /// </summary>
    public bool CommitsDuringTransfer { get; set; }

    /// <summary>
    /// Gets or sets a test given each operation and path before it changes anything; a code it returns fails the request
    /// cleanly with that code, so nothing is committed.
    /// </summary>
    public Func<string, string, FileSystemErrorCode?>? FailBeforeCommit { get; set; }

    /// <summary>Gets or sets whether a removal is answered as done while nothing is removed, as a remote that reports work it did not do.</summary>
    public bool IgnoresDeletions { get; set; }

    /// <summary>
    /// Gets or sets a test given a folder's relative path and how many of its children a listing has already returned; a
    /// code it returns fails the listing at that point, as a service failing part-way through its pages would.
    /// </summary>
    public Func<string, int, FileSystemErrorCode?>? FailListingPartway { get; set; }

    /// <summary>
    /// Gets or sets a test given a folder's relative path when it is listed; a task it returns holds the listing until it
    /// completes or the listing's token is cancelled, as a request Proton leaves hanging would.
    /// </summary>
    public Func<string, Task?>? ListingHold { get; set; }

    /// <summary>
    /// Gets or sets a test given a file's relative path when its content is read; a code it returns fails the read after
    /// half the bytes are written to the destination, as a transfer cut off or refused part-way would.
    /// </summary>
    public Func<string, FileSystemErrorCode?>? FailReadPartway { get; set; }

    /// <summary>
    /// Gets or sets a test given a file's relative path when it is opened for reading; a task it returns holds the
    /// opening until it completes, as a transfer that makes no progress would.
    /// </summary>
    public Func<string, Task?>? ReadGate { get; set; }

    /// <summary>
    /// Gets the attempt identifier a caller attaches to the create or revision it is starting, which the commit stores on
    /// the node as Proton stores it in the revision's signed metadata.
    /// </summary>
    public AsyncLocal<string?> AttemptScope { get; } = new();

    /// <summary>Gets every call by operation name, including failed ones.</summary>
    public ConcurrentDictionary<string, int> Calls { get; } = new();

    /// <summary>Gets the committed mutations and the engine's backup requests in order, as operation and relative path.</summary>
    public ConcurrentQueue<(string Operation, string Path)> Effects { get; } = new();

    /// <summary>Gets the relative paths moved into recoverable Trash, descendants included.</summary>
    public ConcurrentQueue<string> Trash { get; } = new();

    public void Connect(string syncRootPath, IFileHydrationDemandHandler<TId> fileHydrationDemandHandler) => Count();

    public Task DisconnectAsync()
    {
        Count();
        return Task.CompletedTask;
    }

    public Task<NodeInfo<TId>> GetInfoAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Count();

        if (IsRoot(info))
        {
            return Task.FromResult(NodeInfo<TId>.Directory().WithId(RootInfo.NodeId).WithName(string.Empty));
        }

        lock (_gate)
        {
            var (node, treeRoot) = ResolveExisting(info);
            return Task.FromResult(ToInfo(node, treeRoot));
        }
    }

    public async IAsyncEnumerable<NodeInfo<TId>> EnumerateAsync(NodeInfo<TId> info, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Count();
        await Task.Yield();

        if (info.IsEmpty)
        {
            yield return NodeInfo<TId>.Directory()
                .WithId(RootInfo.NodeId)
                .WithName(RootInfo.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .WithRoot(RootInfo);
            yield break;
        }

        NodeInfo<TId>[] children;
        string folderPath;
        lock (_gate)
        {
            var (node, treeRoot) = ResolveExisting(info);
            if (!node.IsDirectory)
            {
                throw Failure(FileSystemErrorCode.MetadataMismatch, info.Id);
            }

            children = node.Children.Select(child => ListingReportsPaths ? ToInfo(child, treeRoot) : ToInfo(child, treeRoot).WithPath(string.Empty)).ToArray();
            folderPath = node.RelativePath(treeRoot);
        }

        if (ListingHold?.Invoke(folderPath) is { } held)
        {
            await held.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var returned = 0; returned < children.Length; returned++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailListingPartway?.Invoke(folderPath, returned) is { } code)
            {
                throw Failure(code, info.Id);
            }

            yield return children[returned];
        }
    }

    public Task<NodeInfo<TId>> CreateDirectoryAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Count();
        lock (_gate)
        {
            var (parent, treeRoot) = ResolveParent(info);
            FailIfRequested("create-folder", Join(parent.RelativePath(treeRoot), info.Name), info.Id);
            EnsureNameFree(parent, info.Name);
            var node = TreeOf(treeRoot).Folder(parent, info.Name);
            var result = ToInfo(node, treeRoot);
            Commit("create-folder", node, treeRoot, info.Id);
            return Task.FromResult(result);
        }
    }

    public Task<IDestinationRevision<TId>> CreateFileAsync(
        NodeInfo<TId> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        Count();
        var attemptId = AttemptScope.Value;
        SyntheticNode<TId> parent, treeRoot;
        lock (_gate)
        {
            (parent, treeRoot) = ResolveParent(info);
            EnsureNameFree(parent, info.Name);
        }

        IDestinationRevision<TId> destination = new SyntheticDestinationRevision<TId>(
            info,
            _writesVerifyChecksum,
            !_readsExposeContentStream,
            bytes =>
            {
                lock (_gate)
                {
                    FailIfRequested("create-file", Join(parent.RelativePath(treeRoot), info.Name), info.Id);
                    EnsureNameFree(parent, info.Name);
                    var tree = TreeOf(treeRoot);
                    var node = tree.File(parent, info.Name, bytes);
                    node.AttemptId = attemptId;
                    node.LastWriteTimeUtc = info.LastWriteTimeUtc != default ? info.LastWriteTimeUtc : tree.Now;
                    var result = ToInfo(node, treeRoot);
                    Commit("create-file", node, treeRoot, info.Id);
                    return result;
                }
            },
            CommitsDuringTransfer);

        return Task.FromResult(destination);
    }

    public Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Count();
        lock (_gate)
        {
            var (node, treeRoot) = ResolveExisting(info);
            if (node.IsDirectory)
            {
                throw Failure(FileSystemErrorCode.MetadataMismatch, info.Id);
            }

            EnsureMetadataMatches(info, node);
            var path = node.RelativePath(treeRoot);
            FailIfRequested("read", path, info.Id);
            Func<Exception>? partway = FailReadPartway?.Invoke(path) is { } code ? () => Failure(code, info.Id) : null;
            ISourceRevision source = new SyntheticSourceRevision(node.Content.ToArray(), node.LastWriteTimeUtc, _readsExposeContentStream, partway);
            return ReadGate?.Invoke(path) is { } gate ? AfterAsync(gate, source) : Task.FromResult(source);
        }

        static async Task<ISourceRevision> AfterAsync(Task gate, ISourceRevision source)
        {
            await gate.ConfigureAwait(false);
            return source;
        }
    }

    public Task<IDestinationRevision<TId>> CreateRevisionAsync(
        NodeInfo<TId> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        Count();
        var attemptId = AttemptScope.Value;
        SyntheticNode<TId> node, treeRoot;
        lock (_gate)
        {
            (node, treeRoot) = ResolveExisting(info);
            if (node.IsDirectory)
            {
                throw Failure(FileSystemErrorCode.MetadataMismatch, info.Id);
            }

            EnsureMetadataMatches(info, node);
            if (RefusesRevisionsOf?.Invoke(node.Name) == true)
            {
                if (size == 0)
                {
                    return Task.FromResult<IDestinationRevision<TId>>(new SyntheticUnchangedRevision<TId>(ToInfo(node, treeRoot)));
                }

                throw Failure(FileSystemErrorCode.ReadOnlyFile, info.Id);
            }

            // The engine marks an overwrite that must keep the previous local bytes with the Archive attribute; the
            // host is responsible for the backup, so the request is recorded rather than performed.
            if (info.Attributes.HasFlag(FileAttributes.Archive))
            {
                Effects.Enqueue(("backup-requested", node.RelativePath(treeRoot)));
            }
        }

        IDestinationRevision<TId> destination = new SyntheticDestinationRevision<TId>(
            info,
            _writesVerifyChecksum,
            !_readsExposeContentStream,
            bytes =>
            {
                lock (_gate)
                {
                    TreeOf(treeRoot).Write(node, bytes);
                    node.AttemptId = attemptId;
                    node.LastWriteTimeUtc = lastWriteTime;
                    var result = ToInfo(node, treeRoot);
                    Commit("write-revision", node, treeRoot, info.Id);
                    return result;
                }
            },
            CommitsDuringTransfer);

        return Task.FromResult(destination);
    }

    public Task MoveAsync(NodeInfo<TId> info, NodeInfo<TId> destinationInfo, CancellationToken cancellationToken)
    {
        Count();
        lock (_gate)
        {
            MoveLocked(info, destinationInfo);
        }

        return Task.CompletedTask;
    }

    private void MoveLocked(NodeInfo<TId> info, NodeInfo<TId> destinationInfo)
    {
        var (node, treeRoot) = ResolveExisting(info);
        FailIfRequested("move", node.RelativePath(treeRoot), info.Id);
        var tree = TreeOf(treeRoot);
        var newParent = IsDefault(destinationInfo.ParentId) || destinationInfo.ParentId!.Equals(node.Parent!.Id)
            ? node.Parent!
            : tree.Find(destinationInfo.ParentId) ?? throw Failure(FileSystemErrorCode.ObjectNotFound, destinationInfo.ParentId);
        EnsureNameFree(newParent, destinationInfo.Name, except: node);
        tree.Move(node, newParent, destinationInfo.Name);
        Commit("move", node, treeRoot, info.Id);
    }

    public async Task MoveAsync(IReadOnlyList<NodeInfo<TId>> sourceNodes, NodeInfo<TId> destinationInfo, CancellationToken cancellationToken)
    {
        foreach (var source in sourceNodes)
        {
            await MoveAsync(source, destinationInfo.Copy().WithName(source.Name), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Gets or sets a predicate on a node's identity whose removals fail with a network error and remove nothing.</summary>
    public Func<TId, bool>? FailsRemovalOf { get; set; }

    /// <summary>Gets or sets a predicate on a node's identity whose removals take effect and then fail as a lost answer does.</summary>
    public Func<TId, bool>? LosesRemovalAnswerOf { get; set; }

    public Task DeleteAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Count();
        if (IgnoresDeletions)
        {
            return Task.CompletedTask;
        }

        if (info.Id is { } id && FailsRemovalOf?.Invoke(id) == true)
        {
            return Task.FromException(new FileSystemClientException<TId>("The removal's request failed", FileSystemErrorCode.Offline, info.Id));
        }

        if (info.Id is { } lost && LosesRemovalAnswerOf?.Invoke(lost) == true)
        {
            lock (_gate)
            {
                DeleteLocked(info);
            }

            return Task.FromException(new FileSystemClientException<TId>("The removal's answer was lost", FileSystemErrorCode.Offline, info.Id));
        }

        lock (_gate)
        {
            DeleteLocked(info);
        }

        return Task.CompletedTask;
    }

    private void DeleteLocked(NodeInfo<TId> info)
    {
        var (node, treeRoot) = ResolveExisting(info);
        var path = node.RelativePath(treeRoot);
        FailIfRequested(_deletionMovesToTrash ? "trash" : "delete", path, info.Id);

        if (_deletionMovesToTrash)
        {
            foreach (var descendant in SelfAndDescendants(node))
            {
                Trash.Enqueue(descendant.RelativePath(treeRoot));
            }
        }

        var echoed = Echo is not null && ReferenceEquals(treeRoot, _tree.Root) ? EntryFor(node, EventLogChangeType.Deleted) : null;
        var removed = TreeOf(treeRoot).Remove(node);
        Effects.Enqueue((_deletionMovesToTrash ? "trash" : "delete", $"{path} ({removed} objects)"));
        if (echoed is not null)
        {
            Echo!.Invoke(echoed);
        }

        LoseIfRequested(_deletionMovesToTrash ? "trash" : "delete", path, info.Id);
    }

    public Task DeletePermanentlyAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Count();
        lock (_gate)
        {
            var (node, treeRoot) = ResolveExisting(info);
            var path = node.RelativePath(treeRoot);
            var removed = TreeOf(treeRoot).Remove(node);
            Effects.Enqueue(("purge", $"{path} ({removed} objects)"));
            LoseIfRequested("purge", path, info.Id);
        }

        return Task.CompletedTask;
    }

    public Task DeleteRevisionAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Count();
        return Task.CompletedTask;
    }

    public void SetInSyncState(NodeInfo<TId> info) => Count();

    public Task HydrateFileAsync(NodeInfo<TId> info, CancellationToken cancellationToken)
    {
        Count();
        return Task.CompletedTask;
    }

    /// <summary>Builds the event entry a real replica would publish for a node, relative to the expected root.</summary>
    public EventLogEntry<TId> EntryFor(SyntheticNode<TId> node, EventLogChangeType changeType) =>
        new(changeType)
        {
            Id = node.Id,
            ParentId = node.Parent is null ? default : node.Parent.Id,
            Name = node.Name,
            Path = node.RelativePath(_tree.Root),
            RevisionId = node.RevisionId,
            Attributes = node.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal,
            LastWriteTimeUtc = node.LastWriteTimeUtc,
            Size = node.IsDirectory ? null : node.Content.LongLength,
        };

    private static bool IsDefault(TId? id) => id is null || id.Equals(default!);

    private static IEnumerable<SyntheticNode<TId>> SelfAndDescendants(SyntheticNode<TId> node) =>
        node.Children.SelectMany(SelfAndDescendants).Prepend(node);

    private static FileSystemClientException<TId> Failure(FileSystemErrorCode code, TId? objectId) =>
        new($"Synthetic {code}", code, objectId);

    private static void EnsureNameFree(SyntheticNode<TId> parent, string name, SyntheticNode<TId>? except = null)
    {
        if (parent.Children.Any(c => c.Name == name && !ReferenceEquals(c, except)))
        {
            throw Failure(FileSystemErrorCode.DuplicateName, default);
        }
    }

    private static void EnsureMetadataMatches(NodeInfo<TId> expected, SyntheticNode<TId> node)
    {
        if (expected.Size >= 0 && expected.Size != node.Content.LongLength)
        {
            throw Failure(FileSystemErrorCode.MetadataMismatch, node.Id);
        }

        if (expected.LastWriteTimeUtc != default && expected.LastWriteTimeUtc != node.LastWriteTimeUtc)
        {
            throw Failure(FileSystemErrorCode.MetadataMismatch, node.Id);
        }
    }

    private void Count([CallerMemberName] string operation = "") => Calls.AddOrUpdate(operation, 1, (_, n) => n + 1);

    private bool IsRoot(NodeInfo<TId> info) =>
        (IsDefault(info.Id) && string.IsNullOrEmpty(info.Path) && info.Root is not null) ||
        (!IsDefault(info.Id) && info.Id!.Equals(RootInfo.NodeId));

    private SyntheticTree<TId> TreeOf(SyntheticNode<TId> treeRoot) =>
        ReferenceEquals(treeRoot, _tree.Root) ? _tree : Mountpoint!;

    /// <summary>Resolves an existing object as the current storage at the root path presents it.</summary>
    private (SyntheticNode<TId> Node, SyntheticNode<TId> TreeRoot) ResolveExisting(NodeInfo<TId> info)
    {
        switch (Condition)
        {
            case RootCondition.Absent:
                throw Failure(FileSystemErrorCode.DirectoryNotFound, info.Id);

            case RootCondition.EmptyMountpoint or RootCondition.ForeignStorage when VerifiesIdentity:
                throw Failure(FileSystemErrorCode.IdentityMismatch, info.Id);

            case RootCondition.EmptyMountpoint or RootCondition.ForeignStorage:
                var mountRoot = Mountpoint!.Root;
                var byPath = IsRoot(info) ? mountRoot : Mountpoint.FindPath(mountRoot, info.Path);
                return (byPath ?? throw Failure(FileSystemErrorCode.PathNotFound, info.Id), mountRoot);
        }

        if (IsRoot(info))
        {
            return (_tree.Root, _tree.Root);
        }

        var node = !IsDefault(info.Id) ? _tree.Find(info.Id!) ?? (ServesTrashedNodes ? _tree.FindTrashed(info.Id!) : null) : _tree.FindPath(_tree.Root, info.Path);
        return (node ?? throw Failure(FileSystemErrorCode.ObjectNotFound, info.Id), _tree.Root);
    }

    /// <summary>Resolves the parent folder named by a create request.</summary>
    private (SyntheticNode<TId> Parent, SyntheticNode<TId> TreeRoot) ResolveParent(NodeInfo<TId> info)
    {
        var parentInfo = NodeInfo<TId>.Directory()
            .WithId(info.ParentId)
            .WithRoot(info.Root)
            .WithPath(Path.GetDirectoryName(info.Path) ?? string.Empty);

        if (IsDefault(info.ParentId))
        {
            parentInfo = parentInfo.WithId(RootInfo.NodeId);
        }

        var (parent, treeRoot) = ResolveExisting(parentInfo);
        if (!parent.IsDirectory)
        {
            throw Failure(FileSystemErrorCode.MetadataMismatch, info.ParentId);
        }

        return (parent, treeRoot);
    }

    private NodeInfo<TId> ToInfo(SyntheticNode<TId> node, SyntheticNode<TId> treeRoot)
    {
        var info = (node.IsDirectory ? NodeInfo<TId>.Directory() : NodeInfo<TId>.File().WithAttributes(FileAttributes.Normal))
            .WithId(node.Id)
            .WithParentId(ReferenceEquals(node.Parent, treeRoot) ? RootInfo.NodeId : node.Parent is null ? default : node.Parent.Id)
            .WithRoot(RootInfo)
            .WithPath(node.RelativePath(treeRoot))
            .WithName(node.Name)
            .WithLastWriteTimeUtc(node.LastWriteTimeUtc)
            .WithRevisionId(node.RevisionId);

        return node.IsDirectory ? info : info.WithSize(ReportsNoSizeFor?.Invoke(node.Name) == true ? null : node.Content.LongLength).WithSizeOnStorage(node.Content.LongLength);
    }

    private void Commit(string operation, SyntheticNode<TId> node, SyntheticNode<TId> treeRoot, TId? requestedId)
    {
        var path = node.RelativePath(treeRoot);
        Effects.Enqueue((ReferenceEquals(treeRoot, _tree.Root) ? operation : $"{operation}@mountpoint", path));
        if (ReferenceEquals(treeRoot, _tree.Root))
        {
            Echo?.Invoke(EntryFor(node, operation.StartsWith("create-", StringComparison.Ordinal) ? EventLogChangeType.Created : EventLogChangeType.Changed));
        }

        LoseIfRequested(operation, path, requestedId);
    }

    private static string Join(string parent, string name) => parent.Length == 0 ? name : $"{parent}/{name}";

    private void FailIfRequested(string operation, string path, TId? requestedId)
    {
        if (FailBeforeCommit?.Invoke(operation, path) is { } code)
        {
            throw Failure(code, requestedId);
        }
    }

    private void LoseIfRequested(string operation, string path, TId? requestedId)
    {
        if (LoseResponseAfterCommit?.Invoke(operation, path) == true)
        {
            throw Failure(FileSystemErrorCode.TimedOut, requestedId);
        }
    }
}
