using System.Text;

namespace DriveLinux.Service.Remote;

/// <summary>What the signature over a node's name and keys, or over a revision's content, proves about its author.</summary>
public enum Authorship
{
    /// <summary>Signed by an identified author whose signature verified.</summary>
    Verified,

    /// <summary>Accepted without an identified author, as an anonymous upload or content from before content was signed.</summary>
    Anonymous,

    /// <summary>
    /// The signature did not verify, was absent where one is required, or could not be checked because the author's keys
    /// were unavailable. The SDK reports these alike, so they are treated alike: the object is not trusted.
    /// </summary>
    Failed,
}

/// <summary>A file's active revision as Proton reports it: what the uploading client claimed and signed.</summary>
/// <param name="Uid">The revision's full identity, volume, node and revision, as the SDK writes it.</param>
/// <param name="ClaimedSize">The plain size the uploader claimed, or null when it claimed none.</param>
/// <param name="StorageSize">The size Proton reports the revision takes in its storage, which stands for the plain size where none is claimed.</param>
/// <param name="ClaimedSha1">The SHA-1 of the plain content the uploader claimed, or null.</param>
/// <param name="Sha1Verified">Whether the signed metadata holding the SHA-1 decrypted and Proton marks the revision's checksum verified.</param>
/// <param name="AttemptId">The attempt identifier this client wrote into the revision's signed metadata, or null.</param>
/// <param name="CreationTime">When Proton created the revision, which stands for its modification time where none is claimed.</param>
/// <param name="ClaimedModificationTime">The modification time the uploader claimed, or null.</param>
/// <param name="ContentAuthorship">What the signature over the content proves about who wrote it.</param>
public sealed record DriveRevision(
    string Uid,
    long? ClaimedSize,
    long StorageSize,
    ReadOnlyMemory<byte>? ClaimedSha1,
    string? AttemptId,
    DateTime CreationTime = default,
    DateTime? ClaimedModificationTime = null,
    bool Sha1Verified = false,
    Authorship ContentAuthorship = Authorship.Verified);

/// <summary>One node of the remote Drive in plain terms: identity, place, name, kind, Trash state and active revision.</summary>
/// <param name="Uid">The node's full identity, volume and link, as the SDK writes it.</param>
/// <param name="ParentUid">The identity of the folder holding the node, or null for a node with none.</param>
/// <param name="Name">The decrypted name, or null when it cannot be decrypted.</param>
/// <param name="IsFolder">Whether the node is a folder.</param>
/// <param name="IsTrashed">Whether the node is in Trash.</param>
/// <param name="Revision">The active revision of a file; null for a folder.</param>
/// <param name="Authorship">What the signatures over the name and the node's keys prove about its author, the weaker of the two.</param>
/// <param name="AuthorshipFailure">Why the authorship failed, when it did.</param>
public sealed record DriveNode(string Uid, string? ParentUid, string? Name, bool IsFolder, bool IsTrashed, DriveRevision? Revision, Authorship Authorship = Authorship.Verified, string? AuthorshipFailure = null)
{
    /// <summary>
    /// The longest name an ext4 directory entry holds, in bytes of UTF-8. Proton's own clients limit a name to 255
    /// characters, which a name of characters outside ASCII exceeds in bytes.
    /// </summary>
    private const int MaxNameBytes = 255;

    /// <summary>
    /// The local extension of each kind of Proton-native document, the mapping Proton's own clients use. Such a document's
    /// content is held by Proton's editor, and its file revision reads back empty, so locally it is a placeholder that
    /// the extension names as a link to the document rather than an empty file.
    /// </summary>
    private static readonly Dictionary<string, string> NativeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/vnd.proton.doc"] = ".protondoc",
        ["application/vnd.proton.sheet"] = ".protonsheet",
    };

    /// <summary>The media type a file declares; null for a folder.</summary>
    public string? MediaType { get; init; }

    /// <summary>When the node was moved to Trash, which a restore and a later trashing change; null for a node not in Trash.</summary>
    public DateTime? TrashTime { get; init; }

    /// <summary>The local extension of a Proton-native document, or null for any other node.</summary>
    public string? NativeExtension => !IsFolder && MediaType is { } type && NativeExtensions.TryGetValue(type, out var extension) ? extension : null;

    /// <summary>
    /// The name the node takes in a local folder: a Proton-native document's name with its native extension, shortened to
    /// leave room for it within 255 bytes of UTF-8, unless the name already ends with it; any other node's name as it is
    /// when Linux can hold it, and otherwise shortened to 255 bytes keeping a file's extension, where the extension leaves
    /// room for at least one character of the name before it. Two nodes whose names shorten to one local name are two
    /// children of one name, which a listing refuses.
    /// </summary>
    public string? LocalName
    {
        get
        {
            if (Name is null)
            {
                return null;
            }

            if (NativeExtension is { } native && !Name.EndsWith(native, StringComparison.Ordinal))
            {
                return string.Concat(Fitted(Name, MaxNameBytes - Encoding.UTF8.GetByteCount(native)), native);
            }

            if (Encoding.UTF8.GetByteCount(Name) <= MaxNameBytes)
            {
                return Name;
            }

            var extension = IsFolder ? string.Empty : Path.GetExtension(Name);
            var kept = Fitted(Name[..^extension.Length], MaxNameBytes - Encoding.UTF8.GetByteCount(extension));
            return kept.Length > 0 ? string.Concat(kept, extension) : Fitted(Name, MaxNameBytes).ToString();
        }
    }

    /// <summary>
    /// The longest start of a name that fits in <paramref name="bytes"/> bytes of UTF-8, cut only between whole
    /// characters, so no character is split into bytes that are not UTF-8. A lone surrogate counts as the three bytes of
    /// the replacement character it is encoded as.
    /// </summary>
    private static ReadOnlySpan<char> Fitted(string name, int bytes)
    {
        var used = 0;
        var length = 0;
        foreach (var character in name.EnumerateRunes())
        {
            used += character.Utf8SequenceLength;
            if (used > bytes)
            {
                break;
            }

            length += character.Utf16SequenceLength;
        }

        return name.AsSpan(0, length);
    }

    /// <summary>
    /// The name on Proton a local name stands for: the node's own name when the local name is the one it takes locally,
    /// so a move that keeps a shortened name never shortens it on Proton; a Proton-native document's new local name
    /// without its native extension; any other new name as it is.
    /// </summary>
    public string RemoteNameFor(string localName) =>
        Name is not null && localName == LocalName ? Name
        : NativeExtension is { } extension && localName.EndsWith(extension, StringComparison.Ordinal) ? localName[..^extension.Length]
        : localName;
}

/// <summary>What one entry of a volume's change feed reports.</summary>
public enum DriveChangeKind
{
    /// <summary>The cursor moved on with nothing to apply.</summary>
    CursorAdvanced,

    /// <summary>Changes were lost; the state held must be read again from the present.</summary>
    ContinuityLost,

    /// <summary>Access to the volume's changes was lost.</summary>
    ScopeAccessLost,

    /// <summary>A node was created, changed, moved, moved into Trash or became accessible.</summary>
    NodeUpdated,

    /// <summary>A node was deleted for good, from Trash, or became inaccessible.</summary>
    NodeDeleted,
}

/// <summary>One entry of a volume's change feed in plain terms.</summary>
/// <param name="Id">The entry's identity, which is the cursor to resume after it.</param>
/// <param name="Kind">What the entry reports.</param>
/// <param name="NodeUid">The node an update or deletion is about, or null for an entry about none.</param>
/// <param name="ParentUid">The folder Proton reports holding the node, or null where it reports none.</param>
/// <param name="IsTrashed">For an updated node, whether Proton reports it in Trash.</param>
public sealed record DriveChange(string Id, DriveChangeKind Kind, string? NodeUid = null, string? ParentUid = null, bool IsTrashed = false);

/// <summary>
/// The remote Drive as the file-system adapter and the inspector use it, in plain records. Every call may throw the
/// SDK's own exceptions, which the adapter maps to the engine's error codes in one place.
/// </summary>
public interface IDriveNodes
{
    /// <returns>The node, in Trash or not, or null when Proton reports that it does not exist.</returns>
    Task<DriveNode?> GetAsync(string uid, CancellationToken cancellationToken);

    /// <summary>
    /// The nodes among these identities that Proton holds, live or in Trash, read in batches. An identity Proton reports
    /// does not exist is left out; any other failure throws.
    /// </summary>
    IAsyncEnumerable<DriveNode> GetManyAsync(IReadOnlyCollection<string> uids, CancellationToken cancellationToken);

    /// <summary>
    /// The children of a folder. The SDK binding lists live children only; callers still skip a child marked as in Trash.
    /// Proton refuses to list a folder in Trash, so a folder's contents are never read from Trash this way.
    /// </summary>
    IAsyncEnumerable<DriveNode> ChildrenAsync(string folderUid, CancellationToken cancellationToken);

    Task<DriveNode> CreateFolderAsync(string parentUid, string name, CancellationToken cancellationToken);

    /// <summary>
    /// Moves a node, renaming it when the target name differs; a rename is a move to the current parent. The current
    /// parent and name are what the caller last saw, and Proton refuses the move when they no longer hold.
    /// </summary>
    Task MoveAsync(string uid, string currentParentUid, string currentName, string targetParentUid, string targetName, CancellationToken cancellationToken);

    /// <summary>Moves a node, with its descendants, into recoverable Trash.</summary>
    Task TrashAsync(string uid, CancellationToken cancellationToken);

    /// <summary>Restores a node from Trash to the place it was trashed from.</summary>
    Task RestoreAsync(string uid, CancellationToken cancellationToken);

    /// <summary>The identities of the objects in the main volume's Trash, as Proton lists them: the trashed objects themselves.</summary>
    IAsyncEnumerable<string> TrashedAsync(CancellationToken cancellationToken);

    /// <summary>Deletes objects in Trash for good; every one must report its own success, or the call fails.</summary>
    Task DeleteForGoodAsync(IReadOnlyCollection<string> uids, CancellationToken cancellationToken);

    /// <summary>Opens the upload of a new file, signing the attempt identifier, when there is one, into its revision.</summary>
    Task<IDriveUpload> BeginFileAsync(string parentUid, string name, string mediaType, long size, DateTime? lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken);

    /// <summary>Opens the upload of a new revision on top of the active revision named, signing the attempt identifier into it.</summary>
    Task<IDriveUpload> BeginRevisionAsync(string activeRevisionUid, long size, DateTime lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken);

    /// <summary>Opens a revision for reading.</summary>
    Task<IDriveDownload> OpenAsync(string revisionUid, CancellationToken cancellationToken);

    /// <summary>
    /// The changes to the volume holding the root since the cursor, oldest first, each carrying the cursor to resume
    /// after it. Without a cursor there is one entry, which names the latest change as the cursor to start from.
    /// </summary>
    IAsyncEnumerable<DriveChange> ChangesAsync(string rootUid, string? cursor, CancellationToken cancellationToken);
}

/// <summary>An upload opened on the Drive and not yet sent.</summary>
public interface IDriveUpload : IAsyncDisposable
{
    /// <summary>
    /// Sends the content and returns the node and revision Proton committed. When an expected SHA-1 is given, Proton's
    /// SDK refuses content whose digest differs.
    /// </summary>
    Task<(string NodeUid, string RevisionUid)> SendAsync(Stream content, ReadOnlyMemory<byte>? expectedSha1, CancellationToken cancellationToken);
}

/// <summary>A revision opened for reading.</summary>
public interface IDriveDownload : IAsyncDisposable
{
    /// <summary>Copies the revision's content; content or a manifest that fails verification throws, even once every byte has arrived.</summary>
    Task CopyToAsync(Stream destination, CancellationToken cancellationToken);
}
