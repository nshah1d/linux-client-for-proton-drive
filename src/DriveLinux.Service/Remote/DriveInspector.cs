using DriveLinux.Sync;

namespace DriveLinux.Service.Remote;

/// <summary>
/// The remote reads the control layer needs, over the same Drive as the adapter. A deletion is confirmed only on what
/// Proton states: a node in Trash or beneath a folder in Trash, or a node Proton reports does not exist while the remote
/// root still reads back. A failed read, or a root that cannot be read, confirms nothing and is reported as unreadable,
/// because the deletion guard and removal suppression act on a confirmed deletion.
/// </summary>
/// <remarks>
/// Proton marks only the node that was moved to Trash, so a node beneath a trashed folder reads as live by its own state.
/// A node is therefore reported live only when every folder above it is live as well, read by walking its parents to the
/// top of the volume. A claimed SHA-1 is presented only when Proton holds it verified, because the deletion guard retires
/// a local file without a conflict record only when the copy Proton holds is proved to carry the same bytes.
/// </remarks>
internal sealed class DriveInspector(IDriveNodes drive, string rootUid, AttemptScope attempts) : IRemoteInspector
{
    /// <summary>The deepest ancestry walked; a longer chain confirms nothing.</summary>
    private const int MaxDepth = 512;

    public async Task<RemoteLookup> GetNodeAsync(string nodeId, CancellationToken cancellationToken)
    {
        try
        {
            var node = await drive.ReadOneAsync(nodeId, cancellationToken).ConfigureAwait(false);
            if (node is null)
            {
                return await RootReadableAsync(cancellationToken).ConfigureAwait(false)
                    ? new RemoteLookup(RemoteLookupKind.Absent, null)
                    : new RemoteLookup(RemoteLookupKind.Unreadable, null);
            }

            var placed = await PlacedAsync(node, cancellationToken).ConfigureAwait(false);
            return new RemoteLookup(placed, placed == RemoteLookupKind.Unreadable ? null : ToRemote(node));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new RemoteLookup(RemoteLookupKind.Unreadable, null);
        }
    }

    public async Task<RemoteLookup> FindChildAsync(string parentId, string name, CancellationToken cancellationToken)
    {
        try
        {
            var parent = await drive.ReadOneAsync(parentId, cancellationToken).ConfigureAwait(false);
            if (parent is not { IsFolder: true } || await PlacedAsync(parent, cancellationToken).ConfigureAwait(false) != RemoteLookupKind.Live)
            {
                return new RemoteLookup(RemoteLookupKind.Unreadable, null);
            }

            await foreach (var child in drive.ChildrenAsync(parentId, cancellationToken).ConfigureAwait(false))
            {
                if (child.IsTrashed)
                {
                    continue;
                }

                if (child.Name is null)
                {
                    return new RemoteLookup(RemoteLookupKind.Unreadable, null);
                }

                if (child.LocalName == name)
                {
                    return new RemoteLookup(RemoteLookupKind.Live, ToRemote(child));
                }
            }

            return new RemoteLookup(RemoteLookupKind.Absent, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new RemoteLookup(RemoteLookupKind.Unreadable, null);
        }
    }

    public async Task<RemoteFolderListing> ChildrenByNameAsync(string parentId, CancellationToken cancellationToken)
    {
        try
        {
            var parent = await drive.ReadOneAsync(parentId, cancellationToken).ConfigureAwait(false);
            if (parent is null)
            {
                return new RemoteFolderListing(await RootReadableAsync(cancellationToken).ConfigureAwait(false) ? RemoteLookupKind.Absent : RemoteLookupKind.Unreadable, null);
            }

            var placed = parent.IsFolder ? await PlacedAsync(parent, folders: null, cancellationToken).ConfigureAwait(false) : RemoteLookupKind.Unreadable;
            if (placed != RemoteLookupKind.Live)
            {
                return new RemoteFolderListing(placed, null);
            }

            var children = new Dictionary<string, RemoteNode>(StringComparer.Ordinal);
            await foreach (var child in drive.ChildrenAsync(parentId, cancellationToken).ConfigureAwait(false))
            {
                if (child.IsTrashed)
                {
                    continue;
                }

                if (child.Name is null)
                {
                    return new RemoteFolderListing(RemoteLookupKind.Unreadable, null);
                }

                children.TryAdd(child.LocalName!, ToRemote(child));
            }

            return new RemoteFolderListing(RemoteLookupKind.Live, children);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new RemoteFolderListing(RemoteLookupKind.Unreadable, null);
        }
    }

    public async Task<IReadOnlyDictionary<string, RemoteLookup>> LookupManyAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        var answers = new Dictionary<string, RemoteLookup>(StringComparer.Ordinal);
        if (nodeIds.Count == 0)
        {
            return answers;
        }

        try
        {
            var found = await drive.ReadManyAsync(nodeIds, cancellationToken).ConfigureAwait(false);

            // Every folder above the nodes is read once for the whole call, so many nodes in one tree cost their own reads
            // and their folders', not their folders' once per node.
            var folders = new Dictionary<string, DriveNode?>(StringComparer.Ordinal);
            bool? rootReadable = null;
            var asked = nodeIds.Distinct(StringComparer.Ordinal).ToList();
            foreach (var id in asked)
            {
                if (!found.TryGetValue(id, out var node))
                {
                    rootReadable ??= await RootReadableAsync(cancellationToken).ConfigureAwait(false);
                    answers[id] = new RemoteLookup(rootReadable.Value ? RemoteLookupKind.Absent : RemoteLookupKind.Unreadable, null);
                    continue;
                }

                var placed = await PlacedAsync(node, folders, cancellationToken).ConfigureAwait(false);
                answers[id] = new RemoteLookup(placed, placed == RemoteLookupKind.Unreadable ? null : ToRemote(node));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            foreach (var id in nodeIds)
            {
                answers[id] = new RemoteLookup(RemoteLookupKind.Unreadable, null);
            }
        }

        return answers;
    }

    /// <summary>
    /// The nodes Proton holds among these identities, live or in Trash, read in batches. This is how the contents of a
    /// trashed folder are reached, because Proton refuses to list a folder in Trash. A failed read throws.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, RemoteNode>> NodesAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        var nodes = new Dictionary<string, RemoteNode>(StringComparer.Ordinal);
        if (nodeIds.Count == 0)
        {
            return nodes;
        }

        var asked = nodeIds.ToHashSet(StringComparer.Ordinal);
        await foreach (var node in drive.GetManyAsync(nodeIds, cancellationToken).ConfigureAwait(false))
        {
            if (asked.Contains(node.Uid))
            {
                nodes[node.Uid] = ToRemote(node);
            }
        }

        return nodes;
    }

    /// <summary>
    /// The nodes Proton holds among these identities as they now stand, live or in Trash, read in batches with every node a
    /// batch left out read alone, so a node Proton holds is never taken for one it does not. A name is given as the engine
    /// holds names, and as none when it cannot be decrypted or its signature failed, as the event source refuses such a
    /// name. A failed read throws.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, RemoteNodeState>> StatesAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        var states = new Dictionary<string, RemoteNodeState>(StringComparer.Ordinal);
        if (nodeIds.Count == 0)
        {
            return states;
        }

        var found = await drive.ReadManyAsync(nodeIds, cancellationToken).ConfigureAwait(false);
        foreach (var id in nodeIds.Distinct(StringComparer.Ordinal))
        {
            if (found.TryGetValue(id, out var node))
            {
                states[id] = new RemoteNodeState(
                    node.Uid,
                    node.ParentUid,
                    node.Name is null || node.Authorship == Authorship.Failed ? null : node.LocalName,
                    node.IsFolder,
                    node.IsFolder ? null : node.Revision?.Uid,
                    node.IsTrashed);
            }
        }

        return states;
    }

    public IDisposable BeginAttempt(string attemptId) => attempts.Begin(attemptId);

    internal static RemoteNode ToRemote(DriveNode node) =>
        new(
            node.Uid,
            node.LocalName ?? string.Empty,
            node.IsFolder,
            node.IsFolder ? 0 : node.Revision?.ClaimedSize ?? -1,
            node is { Authorship: Authorship.Verified, Revision: { Sha1Verified: true, ContentAuthorship: Authorship.Verified } revision } ? revision.ClaimedSha1 : null,
            node.Revision?.AttemptId);

    /// <summary>
    /// Live when the node and every folder above it are live, Trashed when any of them is in Trash, and Unreadable when
    /// what stands above it cannot be found, is no folder, or the chain of parents does not end.
    /// </summary>
    private Task<RemoteLookupKind> PlacedAsync(DriveNode node, CancellationToken cancellationToken) => PlacedAsync(node, folders: null, cancellationToken);

    /// <param name="node">The node to place.</param>
    /// <param name="folders">Folders already read in the same call, by identity, so each is read from Proton once for it.</param>
    /// <param name="cancellationToken">Ends the reads of the folders above the node.</param>
    private async Task<RemoteLookupKind> PlacedAsync(DriveNode node, Dictionary<string, DriveNode?>? folders, CancellationToken cancellationToken)
    {
        var current = node;
        var seen = new HashSet<string>(StringComparer.Ordinal) { node.Uid };
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (current.IsTrashed)
            {
                return RemoteLookupKind.Trashed;
            }

            if (current.ParentUid is not { } parentUid)
            {
                return RemoteLookupKind.Live;
            }

            if (!seen.Add(parentUid) || await FolderAsync(parentUid, folders, cancellationToken).ConfigureAwait(false) is not { IsFolder: true } parent)
            {
                return RemoteLookupKind.Unreadable;
            }

            current = parent;
        }

        return RemoteLookupKind.Unreadable;
    }

    private async Task<DriveNode?> FolderAsync(string uid, Dictionary<string, DriveNode?>? folders, CancellationToken cancellationToken)
    {
        if (folders is null)
        {
            return await drive.ReadOneAsync(uid, cancellationToken).ConfigureAwait(false);
        }

        if (!folders.TryGetValue(uid, out var folder))
        {
            folder = folders[uid] = await drive.ReadOneAsync(uid, cancellationToken).ConfigureAwait(false);
        }

        return folder;
    }

    private async Task<bool> RootReadableAsync(CancellationToken cancellationToken) =>
        await RootAsync(cancellationToken).ConfigureAwait(false) == RemoteLookupKind.Live;

    /// <remarks>
    /// The SDK answers a read of a node from its cache when it can, so a root read back that way can outlive the account's
    /// access to it. The root's children are therefore listed first, which always asks Proton: a folder this account can
    /// no longer reach is refused there as one that does not exist, or as one it lacks the permission to read.
    /// </remarks>
    public async Task<RemoteLookupKind> RootAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var _ in drive.ChildrenAsync(rootUid, cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            return await drive.ReadOneAsync(rootUid, cancellationToken).ConfigureAwait(false) is { IsFolder: true } root
                ? await PlacedAsync(root, cancellationToken).ConfigureAwait(false) switch
                {
                    RemoteLookupKind.Live => RemoteLookupKind.Live,
                    RemoteLookupKind.Trashed => RemoteLookupKind.Trashed,
                    _ => RemoteLookupKind.Unreadable,
                }
                : RemoteLookupKind.Absent;
        }
        catch (Exception exception) when (OutOfReach(exception))
        {
            return RemoteLookupKind.Absent;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return RemoteLookupKind.Unreadable;
        }
    }

    public async Task<IReadOnlyList<string>?> AncestryAsync(string nodeId, CancellationToken cancellationToken)
    {
        try
        {
            var ancestry = new List<string>();
            var current = await drive.ReadOneAsync(nodeId, cancellationToken).ConfigureAwait(false);
            for (var depth = 0; current is not null && depth < MaxDepth; depth++)
            {
                if (current.ParentUid is not { } parentUid)
                {
                    return ancestry;
                }

                if (ancestry.Contains(parentUid, StringComparer.Ordinal))
                {
                    return null;
                }

                ancestry.Add(parentUid);
                current = await drive.ReadOneAsync(parentUid, cancellationToken).ConfigureAwait(false) is { IsFolder: true } parent ? parent : null;
            }

            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Whether Proton refused a read because the node does not exist for this account, or because the account may not read it.</summary>
    private static bool OutOfReach(Exception exception) => exception is Proton.Drive.Sdk.Nodes.NodeNotFoundException
        or Proton.Sdk.Api.ProtonApiException { Code: RemoteErrors.DoesNotExist or RemoteErrors.NotEnoughPermissions };
}

/// <summary>
/// The attempt identifier of the create or revision being started on the current asynchronous flow, shared by the
/// inspector, which the attempt guard asks to begin an attempt, and the adapter, which signs the identifier into the
/// revision it opens.
/// </summary>
internal sealed class AttemptScope
{
    private readonly AsyncLocal<string?> _current = new();

    public string? Current => _current.Value;

    public IDisposable Begin(string attemptId)
    {
        _current.Value = attemptId;
        return new End(this);
    }

    private sealed class End(AttemptScope scope) : IDisposable
    {
        public void Dispose() => scope._current.Value = null;
    }
}
