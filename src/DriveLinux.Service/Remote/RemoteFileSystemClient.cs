using System.Runtime.CompilerServices;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;

namespace DriveLinux.Service.Remote;

/// <summary>
/// The engine's remote file-system contract over the Drive, rooted at one remote folder. Objects are addressed by their
/// full node identity, never by path. A request for the root's own information is answered from the configured root
/// identity, as the engine's rooted clients do. A file carries its active revision's identity, which is what the
/// engine compares to find a change, and the plain size its uploader claimed; it carries no modification time, so the
/// engine relies on the revision alone, as Proton's own client arranges it. A folder carries no revision and no
/// modification time, because Proton reports no modification time for a folder.
/// </summary>
/// <remarks>
/// A listing that cannot be made faithfully fails rather than leaving anything out: a child whose name cannot be
/// decrypted fails the whole listing with an integrity error, because the engine would read a missing child as a
/// deletion. A listing Proton answers inconsistently fails the same way: a child listed twice, a child whose parent is
/// another folder, or two children with one name, any of which would give the engine a tree Proton does not hold; a
/// listing whose pages repeat ends at its first repeat rather than running on. Every failure the SDK raises reaches the engine as the contract's error code through
/// <see cref="RemoteErrors"/>.
/// <para>
/// Names reach the engine as a local folder holds them: a Proton-native document carries its native extension, as
/// Proton's own clients name its placeholder, and a rename of one goes back to Proton without it.
/// </para>
/// <para>
/// Every change acts only beneath the root, proved by walking the object's parents up to it, and only on the object as
/// the engine last saw it. A rename is a move to the current parent, removal moves an object into Proton's recoverable
/// Trash, and permanent or per-revision deletion is refused.
/// </para>
/// </remarks>
/// <param name="drive">The remote Drive the client reads and changes.</param>
/// <param name="root">The root the client serves, whose remote folder bounds every change.</param>
/// <param name="attempts">The attempt identifier the attempt guard begins around a create or revision, signed into it.</param>
/// <param name="mediaTypes">Chooses the media type a new file declares; the system registry unless given.</param>
/// <param name="placements">The root's folders recently read live, shared with its event source; every folder is read from Proton each time when none is given.</param>
internal sealed class RemoteFileSystemClient(IDriveNodes drive, RootInfo<string> root, AttemptScope? attempts = null, MediaTypes? mediaTypes = null, FolderPlacements? placements = null) : IFileSystemClient<string>
{
    private static readonly MediaTypes SystemMediaTypes = new();

    /// <summary>The deepest ancestry walked when proving an object lies beneath the root.</summary>
    private const int MaxDepth = 512;

    public RootInfo<string> Root { get; } = root;

    public void Connect(string syncRootPath, IFileHydrationDemandHandler<string> fileHydrationDemandHandler)
    {
    }

    public Task DisconnectAsync() => Task.CompletedTask;

    public async Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        if (IsRoot(info))
        {
            return NodeInfo<string>.Directory().WithId(Root.NodeId).WithName(string.Empty);
        }

        var id = RequireId(info.Id);
        return ToInfo(await LiveAsync(id, cancellationToken).ConfigureAwait(false));
    }

    public async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (info.IsEmpty)
        {
            yield return NodeInfo<string>.Directory()
                .WithId(Root.NodeId)
                .WithName(Root.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .WithRoot(Root);
            yield break;
        }

        var id = IsRoot(info) ? Root.NodeId : RequireId(info.Id);
        var folder = await LiveAsync(id, cancellationToken).ConfigureAwait(false);
        if (!folder.IsFolder)
        {
            throw new FileSystemClientException<string>("The selected item is a file. A folder is needed", FileSystemErrorCode.MetadataMismatch, id);
        }

        var children = new List<NodeInfo<string>>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await foreach (var child in drive.ChildrenAsync(id, cancellationToken).ConfigureAwait(false))
            {
                if (!identities.Add(child.Uid) || child.ParentUid != id)
                {
                    throw new FileSystemClientException<string>("Proton Drive returned a duplicate item or an item from another folder. This folder couldn't be listed safely", FileSystemErrorCode.IntegrityFailure, id);
                }

                if (child.IsTrashed)
                {
                    continue;
                }

                if (child.Name is null)
                {
                    throw new FileSystemClientException<string>("Couldn't decrypt an item's name. This folder couldn't be listed safely", FileSystemErrorCode.IntegrityFailure, id);
                }

                if (child.Authorship == Authorship.Failed)
                {
                    throw Untrusted(child);
                }

                if (!names.Add(child.LocalName!))
                {
                    throw new FileSystemClientException<string>("Proton Drive returned two items with the same name. This folder couldn't be listed safely", FileSystemErrorCode.IntegrityFailure, id);
                }

                children.Add(ToInfo(child));
            }
        }
        catch (Exception exception) when (RemoteErrors.Maps(exception))
        {
            throw RemoteErrors.Map(exception, id);
        }

        foreach (var child in children)
        {
            yield return child;
        }
    }

    public async Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        var parentId = string.IsNullOrEmpty(info.ParentId) ? Root.NodeId : info.ParentId;
        if (string.IsNullOrEmpty(info.Name))
        {
            throw new FileSystemClientException<string>("Enter a name for the new folder", FileSystemErrorCode.InvalidName, null);
        }

        var parent = await LiveFolderAsync(parentId, cancellationToken).ConfigureAwait(false);
        if (!parent.IsFolder)
        {
            throw new FileSystemClientException<string>("The parent location is a file. A folder is needed", FileSystemErrorCode.MetadataMismatch, parentId);
        }

        await EnsureWithinRootAsync(parent, moving: null, cancellationToken).ConfigureAwait(false);
        var created = await RemoteAsync(() => drive.CreateFolderAsync(parentId, info.Name, cancellationToken), parentId).ConfigureAwait(false);

        // The node Proton names is read back from Proton, so a folder is mapped only onto a live folder that is where and
        // what was asked for, not onto whatever the answer to the create happened to name.
        DriveNode? made;
        try
        {
            made = await LiveAsync(created.Uid, cancellationToken).ConfigureAwait(false);
        }
        catch (FileSystemClientException<string> exception) when (exception.ErrorCode == FileSystemErrorCode.ObjectNotFound)
        {
            made = null;
        }

        if (made is null || !made.IsFolder || made.ParentUid != parentId || made.Name != info.Name)
        {
            throw new FileSystemClientException<string>("Proton Drive returned a different item after the folder was created", FileSystemErrorCode.IntegrityFailure, created.Uid);
        }

        placements?.Remember(made, created.Uid);
        return NodeInfo<string>.Directory().WithId(created.Uid).WithParentId(parentId).WithRoot(Root).WithName(info.Name);
    }

    /// <remarks>
    /// The attempt identifier is read when the upload is opened, inside the attempt guard's scope; the engine writes the
    /// content later, outside it.
    /// </remarks>
    public async Task<IDestinationRevision<string>> CreateFileAsync(
        NodeInfo<string> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        var parentId = string.IsNullOrEmpty(info.ParentId) ? Root.NodeId : info.ParentId;
        if (string.IsNullOrEmpty(info.Name))
        {
            throw new FileSystemClientException<string>("Enter a name for the new file", FileSystemErrorCode.InvalidName, null);
        }

        var parent = await LiveFolderAsync(parentId, cancellationToken).ConfigureAwait(false);
        if (!parent.IsFolder)
        {
            throw new FileSystemClientException<string>("The parent location is a file. A folder is needed", FileSystemErrorCode.MetadataMismatch, parentId);
        }

        await EnsureWithinRootAsync(parent, moving: null, cancellationToken).ConfigureAwait(false);
        var attemptId = attempts?.Current;
        var mediaType = (mediaTypes ?? SystemMediaTypes).For(info.Name);
        var lastWrite = info.LastWriteTimeUtc == default ? (DateTime?)null : info.LastWriteTimeUtc;
        var upload = await RemoteAsync(() => drive.BeginFileAsync(parentId, info.Name, mediaType, info.Size, lastWrite, attemptId, cancellationToken), parentId).ConfigureAwait(false);
        return new UploadRevision(upload, NodeInfo<string>.File().WithAttributes(FileAttributes.Normal).WithParentId(parentId).WithRoot(Root).WithName(info.Name).WithSize(info.Size), parentId);
    }

    /// <summary>Opens the file's active revision for reading, refusing a file that changed since the engine last saw it.</summary>
    public async Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        var node = await ExpectedAsync(info, cancellationToken, changes: false).ConfigureAwait(false);
        if (node.IsFolder || node.Revision is not { } revision)
        {
            throw new FileSystemClientException<string>("This item has no file version to download", FileSystemErrorCode.MetadataMismatch, node.Uid);
        }

        if (revision.ContentAuthorship == Authorship.Failed)
        {
            throw new FileSystemClientException<string>("Couldn't verify this file version's signature. It wasn't downloaded", FileSystemErrorCode.IntegrityFailure, node.Uid);
        }

        var download = await RemoteAsync(() => drive.OpenAsync(revision.Uid, cancellationToken), node.Uid).ConfigureAwait(false);
        return new DownloadRevision(download, revision, node.Uid);
    }

    /// <remarks>
    /// The new revision is opened on top of the active revision the engine last saw, so content written meanwhile from
    /// elsewhere is never replaced unseen. The attempt identifier is read when the upload is opened.
    /// </remarks>
    public async Task<IDestinationRevision<string>> CreateRevisionAsync(
        NodeInfo<string> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        var node = await ExpectedAsync(info, cancellationToken).ConfigureAwait(false);
        if (node.IsFolder || node.Revision is not { } revision)
        {
            throw new FileSystemClientException<string>("This item has no file version to replace", FileSystemErrorCode.MetadataMismatch, node.Uid);
        }

        // A native document's content lives in Proton's editor and its placeholder holds none, so the empty placeholder is
        // the document as every client holds it. A write that leaves the placeholder empty is in step with the document and
        // sends nothing, which is how a placeholder written to is brought back. Bytes left in it are not a revision of the
        // document: refused as a read-only file, the engine fails the item alone, marks nothing dirty and carries on with
        // the root, so the failure is listed and the local bytes stay in place; sent, the revision would be offered to
        // Proton again at every pass.
        if (node.NativeExtension is not null)
        {
            if (size == 0)
            {
                return new UnchangedRevision(ToInfo(node).WithSize(revision.ClaimedSize ?? revision.StorageSize));
            }

            throw new FileSystemClientException<string>("Edit Proton documents in Proton's editor. Changes to the local placeholder stay on this computer and aren't uploaded. Empty the placeholder to bring it back in sync", FileSystemErrorCode.ReadOnlyFile, node.Uid);
        }

        var attemptId = attempts?.Current;
        var upload = await RemoteAsync(() => drive.BeginRevisionAsync(revision.Uid, size, lastWriteTime, attemptId, cancellationToken), node.Uid).ConfigureAwait(false);
        return new UploadRevision(upload, NodeInfo<string>.File().WithAttributes(FileAttributes.Normal).WithId(node.Uid).WithParentId(node.ParentUid).WithRoot(Root).WithName(node.LocalName ?? info.Name).WithSize(size), node.Uid);
    }

    public async Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
    {
        var node = await ExpectedAsync(info, cancellationToken).ConfigureAwait(false);
        var targetParent = string.IsNullOrEmpty(destinationInfo.ParentId) ? node.ParentUid! : destinationInfo.ParentId;
        var targetName = string.IsNullOrEmpty(destinationInfo.Name) ? node.Name ?? string.Empty : node.RemoteNameFor(destinationInfo.Name);
        if (targetParent != node.ParentUid)
        {
            var parent = await LiveFolderAsync(targetParent, cancellationToken).ConfigureAwait(false);
            if (!parent.IsFolder)
            {
                throw new FileSystemClientException<string>("The destination is a file. Choose a folder", FileSystemErrorCode.MetadataMismatch, targetParent);
            }

            await EnsureWithinRootAsync(parent, moving: node.Uid, cancellationToken, confirmed: true).ConfigureAwait(false);
        }

        await RemoteAsync(
            async () =>
            {
                await drive.MoveAsync(node.Uid, node.ParentUid!, node.Name ?? string.Empty, targetParent, targetName, cancellationToken).ConfigureAwait(false);
                return true;
            },
            node.Uid).ConfigureAwait(false);
        placements?.Forget(node.Uid);
    }

    public async Task MoveAsync(IReadOnlyList<NodeInfo<string>> sourceNodes, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
    {
        foreach (var source in sourceNodes)
        {
            await MoveAsync(source, destinationInfo.Copy().WithName(source.Name), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Moves the object and its descendants into Proton's recoverable Trash.</summary>
    public async Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        var node = await ExpectedAsync(info, cancellationToken).ConfigureAwait(false);
        await RemoteAsync(
            async () =>
            {
                await drive.TrashAsync(node.Uid, cancellationToken).ConfigureAwait(false);
                return true;
            },
            node.Uid).ConfigureAwait(false);
        placements?.Forget(node.Uid);
    }

    /// <summary>Refused: permanent removal needs a single-use ticket bound to exact remote identities, which the engine never holds.</summary>
    public Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        throw new FileSystemClientException<string>("Permanent deletion needs a single-use deletion code", FileSystemErrorCode.UnauthorizedAccess, info.Id);

    /// <summary>Refused: a revision is never deleted on its own, so every earlier version stays recoverable in Proton.</summary>
    public Task DeleteRevisionAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        throw new FileSystemClientException<string>("Individual file versions can't be deleted", FileSystemErrorCode.UnauthorizedAccess, info.Id);

    public void SetInSyncState(NodeInfo<string> info)
    {
    }

    public Task HydrateFileAsync(NodeInfo<string> info, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The node as the engine sees it, rooted here. A file carries the size Proton stores for its active revision beside the
    /// size its uploader claimed, because the engine holds a file whose uploader claimed none at its stored size; without it
    /// such a file is held at 0 bytes, and every read the engine asks for at that size is refused as changed.
    /// </summary>
    internal NodeInfo<string> ToInfo(DriveNode node)
    {
        var info = (node.IsFolder ? NodeInfo<string>.Directory() : NodeInfo<string>.File().WithAttributes(FileAttributes.Normal))
            .WithId(node.Uid)
            .WithParentId(node.ParentUid)
            .WithRoot(Root)
            .WithName(node.LocalName ?? string.Empty);

        return node.IsFolder ? info : info.WithRevisionId(node.Revision?.Uid).WithSize(node.Revision?.ClaimedSize).WithSizeOnStorage(node.Revision?.StorageSize ?? 0);
    }

    /// <summary>The live node with an identity; a node in Trash or gone is not found.</summary>
    internal async Task<DriveNode> LiveAsync(string id, CancellationToken cancellationToken)
    {
        DriveNode? node;
        try
        {
            node = await drive.GetAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (RemoteErrors.Maps(exception))
        {
            throw RemoteErrors.Map(exception, id);
        }

        return node switch
        {
            null or { IsTrashed: true } => throw new FileSystemClientException<string>("This item is missing or in Trash", FileSystemErrorCode.ObjectNotFound, id),
            { Authorship: Authorship.Failed } => throw Untrusted(node),
            _ => node,
        };
    }

    /// <summary>A folder a request is made in: the root's held reading of it while fresh, otherwise read live as <see cref="LiveAsync"/> reads it and held.</summary>
    private async Task<DriveNode> LiveFolderAsync(string id, CancellationToken cancellationToken)
    {
        if (placements?.Fresh(id) is { } held)
        {
            return held;
        }

        var node = await LiveAsync(id, cancellationToken).ConfigureAwait(false);
        placements?.Remember(node, id);
        return node;
    }

    /// <summary>
    /// The refusal of a node whose name or keys failed signature verification. It is an integrity failure, which the
    /// engine answers by keeping what it knew of the object and its folder and listing the object as failing, so nothing
    /// is created, changed or removed on the strength of metadata that could not be authenticated.
    /// </summary>
    private static FileSystemClientException<string> Untrusted(DriveNode node) =>
        new($"Couldn't verify this item's name or encryption keys. No action was taken: {node.AuthorshipFailure}", FileSystemErrorCode.IntegrityFailure, node.Uid);

    /// <summary>
    /// The live object the request names, as the engine last saw it: a different kind, parent, name, active revision or
    /// size is a metadata mismatch, so a change made meanwhile is never overwritten, moved or trashed unseen. The root
    /// itself is never moved or trashed, and an object outside the root is never touched. A request that
    /// <paramref name="changes"/> the object rests on its ancestry as Proton holds it now, not on the root's held readings.
    /// </summary>
    private async Task<DriveNode> ExpectedAsync(NodeInfo<string> info, CancellationToken cancellationToken, bool changes = true)
    {
        var id = RequireId(info.Id);
        if (id == Root.NodeId)
        {
            throw new FileSystemClientException<string>("The synced Proton Drive folder itself can't be moved or removed", FileSystemErrorCode.UnauthorizedAccess, id);
        }

        var node = await LiveAsync(id, cancellationToken).ConfigureAwait(false);
        if (info.IsDirectory() != node.IsFolder
            || (!string.IsNullOrEmpty(info.ParentId) && info.ParentId != node.ParentUid)
            || (!string.IsNullOrEmpty(info.Name) && info.Name != node.LocalName)
            || (!node.IsFolder && info.RevisionId is not null && info.RevisionId != node.Revision?.Uid)
            || (!node.IsFolder && info.Size >= 0 && info.Size != node.Revision?.ClaimedSize && info.Size != node.Revision?.StorageSize))
        {
            throw new FileSystemClientException<string>("This item changed since it was last checked", FileSystemErrorCode.MetadataMismatch, id);
        }

        await EnsureWithinRootAsync(node, moving: null, cancellationToken, confirmed: changes).ConfigureAwait(false);
        return node;
    }

    /// <summary>
    /// Proves an object lies beneath the root by walking its parents up to it. An object whose ancestry leaves the root,
    /// passes through Trash or through the object being moved, or cannot be read is refused, so no request ever acts
    /// outside the mapped folder or moves a folder into itself. Folders the root holds as recently read live are taken
    /// as read, so a change in a deep folder reads only the folders on the way that are not held.
    /// </summary>
    /// <remarks>
    /// A held reading may be up to <see cref="FolderPlacements.Lifetime"/> old, so a folder moved out of the root on the
    /// web is still found inside until its feed event arrives. A create landing in that folder is a request the person
    /// made of a folder they moved; a request that changes an existing object would reach content outside the mapped
    /// folder. When <paramref name="confirmed"/>, the ancestry walked is read again from Proton in one batched call and
    /// must still hold, link for link, before the request is sent.
    /// </remarks>
    private async Task EnsureWithinRootAsync(DriveNode node, string? moving, CancellationToken cancellationToken, bool confirmed = false)
    {
        var current = node;
        var ancestry = new List<DriveNode>();
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (current.Uid == moving)
            {
                throw new FileSystemClientException<string>("A folder can't be moved inside itself", FileSystemErrorCode.UnauthorizedAccess, moving);
            }

            if (current.Uid == Root.NodeId)
            {
                if (confirmed && placements is not null && ancestry.Count > 0)
                {
                    await ConfirmAncestryAsync(node, ancestry, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if (current.ParentUid is not { } parentUid)
            {
                break;
            }

            var parent = await RemoteAsync(
                () => placements is null ? drive.GetAsync(parentUid, cancellationToken) : placements.FolderAsync(drive, parentUid, cancellationToken),
                parentUid).ConfigureAwait(false);
            if (parent is not { IsTrashed: false })
            {
                break;
            }

            ancestry.Add(parent);
            current = parent;
        }

        throw new FileSystemClientException<string>("This item is outside the synced Proton Drive folder", FileSystemErrorCode.UnauthorizedAccess, node.Uid);
    }

    /// <summary>
    /// Reads every folder of a walked ancestry again from Proton in one batched call, with any folder the batch left out
    /// read alone: each must still be a live folder whose name and keys verify, holding the one below it, up to the root. Anything else refuses the request as outside
    /// the mapped folder and forgets the readings that misled it. A move made between this read and the request itself
    /// is not fenced, because Proton offers no condition on an ancestor.
    /// </summary>
    private async Task ConfirmAncestryAsync(DriveNode node, List<DriveNode> ancestry, CancellationToken cancellationToken)
    {
        var read = await RemoteAsync(
            () => drive.ReadManyAsync(ancestry.Select(folder => folder.Uid).ToList(), cancellationToken),
            node.Uid).ConfigureAwait(false);

        var below = node;
        foreach (var held in ancestry)
        {
            if (below.ParentUid != held.Uid
                || !read.TryGetValue(held.Uid, out var folder)
                || folder is not { IsFolder: true, IsTrashed: false }
                || folder.Authorship == Authorship.Failed)
            {
                foreach (var misleading in ancestry)
                {
                    placements?.Forget(misleading.Uid);
                }

                throw new FileSystemClientException<string>("This item is outside the synced Proton Drive folder", FileSystemErrorCode.UnauthorizedAccess, node.Uid);
            }

            placements?.Remember(folder, folder.Uid);
            below = folder;
        }
    }

    private static async Task<T> RemoteAsync<T>(Func<Task<T>> call, string? objectId)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (RemoteErrors.Maps(exception))
        {
            throw RemoteErrors.Map(exception, objectId);
        }
    }

    private static string RequireId(string? id) =>
        string.IsNullOrEmpty(id)
            ? throw new FileSystemClientException<string>("A remote object is addressed by identity, never by path", FileSystemErrorCode.PathBasedAccessNotSupported, null)
            : id;

    private bool IsRoot(NodeInfo<string> info) =>
        (string.IsNullOrEmpty(info.Id) && string.IsNullOrEmpty(info.Path) && info.Root is not null) || info.Id == Root.NodeId;
}
