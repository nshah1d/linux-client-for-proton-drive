namespace DriveLinux.Sync;

/// <summary>What a remote lookup established about a node.</summary>
public enum RemoteLookupKind
{
    /// <summary>The node and every folder above it are live in the namespace.</summary>
    Live,

    /// <summary>The node, or a folder above it, is in Trash, so its deletion is confirmed and it can be restored.</summary>
    Trashed,

    /// <summary>The node is gone while its share remains readable, so its deletion is confirmed.</summary>
    Absent,

    /// <summary>The node or its share could not be read, so nothing about it is confirmed.</summary>
    Unreadable,
}

/// <summary>A remote node as read back from Proton: identity, kind, size, claimed digest and attempt identifier.</summary>
public sealed record RemoteNode(string Id, string Name, bool IsDirectory, long Size, ReadOnlyMemory<byte>? ClaimedSha1, string? AttemptId);

/// <summary>
/// A node as Proton now holds it, read by its identity: the folder it lies in, its name as the engine holds names, or null
/// when the name cannot be decrypted or its signature does not verify, its kind, the revision a file holds, and whether
/// the node itself was moved to Trash.
/// </summary>
public sealed record RemoteNodeState(string Id, string? ParentId, string? Name, bool IsDirectory, string? RevisionId, bool Trashed);

/// <summary>
/// A folder's listing: its live children by name when the folder is live, or what the folder is when it is not, in Trash,
/// gone, or unreadable.
/// </summary>
public sealed record RemoteFolderListing(RemoteLookupKind Kind, IReadOnlyDictionary<string, RemoteNode>? Children);

/// <summary>The outcome of a lookup, with the node when it could be read.</summary>
public sealed record RemoteLookup(RemoteLookupKind Kind, RemoteNode? Node)
{
    public bool ConfirmsDeletion => Kind is RemoteLookupKind.Trashed or RemoteLookupKind.Absent;

    /// <summary>
    /// The answer a batched read gave for one node, or unreadable when it gave none, so a read that answers part of what
    /// it was asked never passes for a reading of the rest.
    /// </summary>
    public static RemoteLookup AnswerFor(IReadOnlyDictionary<string, RemoteLookup> answers, string nodeId) =>
        answers.TryGetValue(nodeId, out var answer) ? answer : new RemoteLookup(RemoteLookupKind.Unreadable, null);
}

/// <summary>
/// The reads and the attempt marking the control layer needs from the remote adapter beyond the engine's contract. The
/// SDK provides each of them publicly: node lookup with Trash state, a child lookup by name, the active revision's
/// claimed SHA-1, and additional metadata written into a revision's signed extended attributes.
/// </summary>
public interface IRemoteInspector
{
    Task<RemoteLookup> GetNodeAsync(string nodeId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether this account can still reach the root's remote folder, read from the remote itself and never from a cache:
    /// live, in Trash, absent when the folder is gone for this account because it was deleted for good or its share was
    /// withdrawn, or unreadable when the read itself failed.
    /// </summary>
    Task<RemoteLookupKind> RootAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The identities of the folders above a node, nearest first, up to the top of its volume, or null when the chain
    /// cannot be read in full; registration uses it to refuse a remote folder inside or around another root's.
    /// </summary>
    Task<IReadOnlyList<string>?> AncestryAsync(string nodeId, CancellationToken cancellationToken);

    Task<RemoteLookup> FindChildAsync(string parentId, string name, CancellationToken cancellationToken);

    /// <summary>
    /// The live children of a live folder, by name, from one listing; or, when the folder is in Trash, gone or cannot be
    /// read, or a child's name cannot be read, that kind with no children. Settling many attempts made in one folder reads
    /// it once this way, where a lookup by name per attempt would list the whole folder each time.
    /// </summary>
    Task<RemoteFolderListing> ChildrenByNameAsync(string parentId, CancellationToken cancellationToken);

    /// <summary>
    /// Each node looked up as <see cref="GetNodeAsync"/> would answer it, for many nodes at once: the nodes are read in
    /// batches and each folder above them once for the whole call, where a lookup per node reads every folder above it
    /// again. A failed read answers every node as unreadable.
    /// </summary>
    Task<IReadOnlyDictionary<string, RemoteLookup>> LookupManyAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken);

    /// <summary>
    /// The nodes Proton holds among these identities, live or in Trash, by identity. An identity Proton reports does not
    /// exist is left out, and a read that fails throws, so a node missing from the answer is never mistaken for one held.
    /// </summary>
    Task<IReadOnlyDictionary<string, RemoteNode>> NodesAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken);

    /// <summary>
    /// The nodes Proton holds among these identities, each as it now stands, live or in Trash, by identity. An identity
    /// Proton reports does not exist is left out, and a read that fails throws, so a node missing from the answer is never
    /// mistaken for one held.
    /// </summary>
    Task<IReadOnlyDictionary<string, RemoteNodeState>> StatesAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken);

    /// <summary>Attaches an attempt identifier to the create or revision started on the current asynchronous flow.</summary>
    IDisposable BeginAttempt(string attemptId);
}
