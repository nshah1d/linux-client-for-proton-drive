using DriveLinux.Sync;

namespace DriveLinux.Testing;

/// <summary>
/// The remote reads the control layer needs, answered from a synthetic replica: live and trashed nodes, children by name,
/// claimed digests and attempt identifiers. Setting <see cref="Unreadable"/> stands in for a remote that cannot be read,
/// and <see cref="RootGone"/> for a root this account can no longer reach, as a withdrawn share is.
/// </summary>
public sealed class SyntheticRemoteInspector(SyntheticTree<string> tree, SyntheticFileSystemClient<string> client) : IRemoteInspector
{
    public bool Unreadable { get; set; }

    public bool RootGone { get; set; }

    /// <summary>
    /// The ancestry of folders outside this tree that the account can read, by identity, answered as Proton answers for
    /// any folder of the Drive, so a second root's folder can be proved apart from this one.
    /// </summary>
    public Dictionary<string, IReadOnlyList<string>> Elsewhere { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets which nodes' ancestry cannot be read in full, answered as null like any other unreadable chain.</summary>
    public Func<string, bool>? AncestryUnreadableFor { get; set; }

    public Task<IReadOnlyList<string>?> AncestryAsync(string nodeId, CancellationToken cancellationToken)
    {
        if (AncestryUnreadableFor?.Invoke(nodeId) == true)
        {
            return Task.FromResult<IReadOnlyList<string>?>(null);
        }

        if (!Unreadable && Elsewhere.TryGetValue(nodeId, out var elsewhere))
        {
            return Task.FromResult<IReadOnlyList<string>?>(elsewhere);
        }

        if (Unreadable || (nodeId == tree.Root.Id ? tree.Root : tree.Find(nodeId)) is not { } node)
        {
            return Task.FromResult<IReadOnlyList<string>?>(null);
        }

        var ancestry = new List<string>();
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            ancestry.Add(parent.Id);
        }

        return Task.FromResult<IReadOnlyList<string>?>(ancestry);
    }

    /// <summary>Gets or sets an answer for the root's lookup that stands in for the rest, as a lookup over a dead link gives.</summary>
    public Func<RemoteLookupKind?>? RootLookup { get; set; }

    public Task<RemoteLookupKind> RootAsync(CancellationToken cancellationToken) =>
        Task.FromResult(RootLookup?.Invoke() ?? (Unreadable ? RemoteLookupKind.Unreadable : RootGone ? RemoteLookupKind.Absent : RemoteLookupKind.Live));

    /// <summary>Gets or sets whether reads by identity fail while single lookups still answer, as a failed batch read would.</summary>
    public bool NodesUnreadable { get; set; }

    /// <summary>Gets or sets an action run with the identity of each node read singly, before the answer is formed.</summary>
    public Action<string>? BeforeNodeAnswer { get; set; }

    /// <summary>
    /// Gets or sets which nodes' single reads never answer, as a request Proton leaves hanging: the read ends only when its
    /// own token is cancelled, which it reports by throwing, or when <see cref="StallReleased"/> is, when it answers unreadable.
    /// </summary>
    public Func<string, bool>? StallsFor { get; set; }

    /// <summary>Gets or sets the token that ends every stalled read as unreadable, so a read given no token of its own still ends.</summary>
    public CancellationToken StallReleased { get; set; }

    /// <summary>Gets a task that completes once a stalled read has been ended by its own token, as a stop that reaches it ends it.</summary>
    public Task StallEndedByItsToken => _stallEndedByItsToken.Task;

    private readonly TaskCompletionSource _stallEndedByItsToken = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<RemoteLookup> GetNodeAsync(string nodeId, CancellationToken cancellationToken)
    {
        BeforeNodeAnswer?.Invoke(nodeId);
        if (StallsFor?.Invoke(nodeId) == true)
        {
            return StallAsync(cancellationToken);
        }

        if (Unreadable || RootGone)
        {
            return Task.FromResult(new RemoteLookup(RemoteLookupKind.Unreadable, null));
        }

        if (tree.Find(nodeId) is { } live)
        {
            return Task.FromResult(new RemoteLookup(RemoteLookupKind.Live, ToRemote(live)));
        }

        return Task.FromResult(tree.FindTrashed(nodeId) is { } trashed
            ? new RemoteLookup(RemoteLookupKind.Trashed, ToRemote(trashed))
            : new RemoteLookup(RemoteLookupKind.Absent, null));
    }

    public Task<RemoteLookup> FindChildAsync(string parentId, string name, CancellationToken cancellationToken)
    {
        if (Unreadable)
        {
            return Task.FromResult(new RemoteLookup(RemoteLookupKind.Unreadable, null));
        }

        var parent = parentId == tree.Root.Id ? tree.Root : tree.Find(parentId);
        var child = parent?.Children.FirstOrDefault(candidate => candidate.Name == name);
        return Task.FromResult(child is null ? new RemoteLookup(RemoteLookupKind.Absent, null) : new RemoteLookup(RemoteLookupKind.Live, ToRemote(child)));
    }

    public async Task<RemoteFolderListing> ChildrenByNameAsync(string parentId, CancellationToken cancellationToken)
    {
        if (Unreadable)
        {
            return new RemoteFolderListing(RemoteLookupKind.Unreadable, null);
        }

        if (parentId != tree.Root.Id && (await GetNodeAsync(parentId, cancellationToken).ConfigureAwait(false)).Kind is var kind && kind != RemoteLookupKind.Live)
        {
            return new RemoteFolderListing(kind, null);
        }

        var parent = parentId == tree.Root.Id ? tree.Root : tree.Find(parentId)!;
        var children = new Dictionary<string, RemoteNode>(StringComparer.Ordinal);
        foreach (var child in parent.Children)
        {
            children.TryAdd(child.Name, ToRemote(child));
        }

        return new RemoteFolderListing(RemoteLookupKind.Live, children);
    }

    /// <summary>Gets or sets which nodes a batched read leaves out of its answer, as a batch answered only in part.</summary>
    public Func<string, bool>? OmitsFromBatch { get; set; }

    public async Task<IReadOnlyDictionary<string, RemoteLookup>> LookupManyAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        var answers = new Dictionary<string, RemoteLookup>(StringComparer.Ordinal);
        foreach (var id in nodeIds.Where(id => OmitsFromBatch?.Invoke(id) != true))
        {
            answers[id] = await GetNodeAsync(id, cancellationToken).ConfigureAwait(false);
        }

        return answers;
    }

    public Task<IReadOnlyDictionary<string, RemoteNode>> NodesAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        if (Unreadable || NodesUnreadable)
        {
            return Task.FromException<IReadOnlyDictionary<string, RemoteNode>>(new IOException("The share cannot be read"));
        }

        var nodes = new Dictionary<string, RemoteNode>(StringComparer.Ordinal);
        foreach (var id in nodeIds)
        {
            if ((tree.Find(id) ?? tree.FindTrashed(id)) is { } node)
            {
                nodes[id] = ToRemote(node);
            }
        }

        return Task.FromResult<IReadOnlyDictionary<string, RemoteNode>>(nodes);
    }

    /// <summary>Gets or sets which nodes' names read as ones that cannot be decrypted, as a broken signature leaves them.</summary>
    public Func<string, bool>? NameUnreadableFor { get; set; }

    /// <summary>
    /// The nodes the tree holds among these identities, live or in Trash, as Proton reads them by identity: a node is in
    /// Trash itself only when it was the one moved there, so a node inside a trashed folder reads under that folder as it
    /// stood. A failed read throws, as a failed batch does.
    /// </summary>
    public Task<IReadOnlyDictionary<string, RemoteNodeState>> StatesAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        if (Unreadable || NodesUnreadable)
        {
            return Task.FromException<IReadOnlyDictionary<string, RemoteNodeState>>(new IOException("The share cannot be read"));
        }

        var states = new Dictionary<string, RemoteNodeState>(StringComparer.Ordinal);
        foreach (var id in nodeIds)
        {
            var live = tree.Find(id);
            if ((live ?? tree.FindTrashed(id)) is { } node)
            {
                var trashed = live is null && (node.Parent is null || tree.FindTrashed(node.Parent.Id) is null);
                states[id] = new RemoteNodeState(
                    node.Id,
                    node.Parent?.Id,
                    NameUnreadableFor?.Invoke(id) == true ? null : node.Name,
                    node.IsDirectory,
                    node.IsDirectory ? null : node.RevisionId,
                    trashed);
            }
        }

        return Task.FromResult<IReadOnlyDictionary<string, RemoteNodeState>>(states);
    }

    public IDisposable BeginAttempt(string attemptId)
    {
        client.AttemptScope.Value = attemptId;
        return new Scope(client);
    }

    private static RemoteNode ToRemote(SyntheticNode<string> node) =>
        new(node.Id, node.Name, node.IsDirectory, node.Content.LongLength, node.IsDirectory ? null : Sha1.Of(node.Content), node.AttemptId);

    private async Task<RemoteLookup> StallAsync(CancellationToken cancellationToken)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, StallReleased);
        try
        {
            await Task.Delay(Timeout.Infinite, either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _stallEndedByItsToken.TrySetResult();
            throw;
        }
        catch (OperationCanceledException)
        {
        }

        return new RemoteLookup(RemoteLookupKind.Unreadable, null);
    }

    private sealed class Scope(SyntheticFileSystemClient<string> client) : IDisposable
    {
        public void Dispose() => client.AttemptScope.Value = null;
    }
}
