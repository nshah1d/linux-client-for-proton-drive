namespace DriveLinux.Local;

/// <summary>What a download's commit changed in the local tree.</summary>
public enum LocalCommitKind
{
    /// <summary>A new file was renamed into place.</summary>
    NewFile,

    /// <summary>A new revision was exchanged with the file at its path, and the previous file kept under another name.</summary>
    Revision,
}

/// <summary>
/// A download committed to the local tree, recorded before the commit so that a crash before the engine records the
/// result can be told apart from a change made by someone else.
/// </summary>
/// <param name="Kind">Whether the commit places a new file or exchanges a revision with the file at the path.</param>
/// <param name="ParentPath">The directory, relative to the root.</param>
/// <param name="Name">The name the committed file takes in that directory.</param>
/// <param name="NewIdentity">The identity of the file the commit places at the path.</param>
/// <param name="PreviousIdentity">For a revision, the identity of the file it replaces.</param>
/// <param name="PreviousName">For a revision, the name in the same directory under which the replaced file is kept.</param>
/// <param name="Sha1">The SHA-1 of the committed content.</param>
/// <param name="PreviousSize">For a revision, the size the replaced file had when it was replaced, or null for a receipt from before this was recorded.</param>
/// <param name="PreviousModified">For a revision, the modification time in nanoseconds since the Unix epoch the replaced file had when it was replaced, or null likewise.</param>
/// <param name="PreviousChanged">For a revision, the status change time in nanoseconds since the Unix epoch of the replaced file once it stood under its kept name, or null where that was not recorded.</param>
/// <param name="PreviousSha1">For a revision, the SHA-1 of what the replaced file was last known to hold before it was replaced, or null where none was known or the receipt is from before this was recorded.</param>
/// <param name="ParentIdentity">The identity of the directory, by which it is found again when it was renamed or moved since, or null for a receipt from before this was recorded.</param>
public sealed record LocalCommit(
    LocalCommitKind Kind,
    string ParentPath,
    string Name,
    long NewIdentity,
    long? PreviousIdentity,
    string? PreviousName,
    byte[] Sha1,
    long? PreviousSize = null,
    long? PreviousModified = null,
    long? PreviousChanged = null,
    byte[]? PreviousSha1 = null,
    long? ParentIdentity = null)
{
    /// <summary>
    /// Whether the replaced file was kept beside the new one under an edit-conflict name, where it synchronises as a file
    /// of its own, rather than under the hidden temporary name that is removed once the revision settles.
    /// </summary>
    public bool KeptAsSibling => Kind == LocalCommitKind.Revision && PreviousName is { } name && !name.StartsWith(".~", StringComparison.Ordinal);
}

/// <summary>What settling a download's receipt did with the replaced file it kept under a hidden name.</summary>
public enum KeptPreviousOutcome
{
    /// <summary>Nothing is left to do for it: it was unchanged and is removed, gone already, or was never kept under a hidden name.</summary>
    Done,

    /// <summary>A process still holds it, or a failure that may pass stopped it being examined; a late write may yet be in it, so the receipt stays open for a later pass.</summary>
    InUse,

    /// <summary>A write reached it after it was replaced, so it now stands under an edit-conflict name of its own.</summary>
    Preserved,
}

/// <summary>What undoing a revision the engine never recorded did.</summary>
public enum RollBackOutcome
{
    /// <summary>The kept previous file is back at the path and the committed file is gone.</summary>
    RolledBack,

    /// <summary>The revision was left as it stands, because the path or the kept name no longer holds what the commit left.</summary>
    LeftStanding,

    /// <summary>A failure that may pass stopped it, so the receipt stays open for another try.</summary>
    TryAgain,
}

/// <summary>Durable storage for download receipts, written before each commit and settled once the engine holds the result.</summary>
public interface ILocalCommitLog
{
    /// <summary>Records a commit durably and returns its receipt number.</summary>
    long Record(LocalCommit commit);

    /// <summary>Changes where a revision's replaced file is kept.</summary>
    void MovePrevious(long receipt, string previousName);

    /// <summary>Records the status change time, in nanoseconds since the Unix epoch, a replaced file has once it stands under its kept name.</summary>
    void RecordPreviousChanged(long receipt, long changed);

    /// <summary>
    /// Records a temporary file a download is about to write, before anything is written to it, so one a crash leaves
    /// behind is found and removed at the next start.
    /// </summary>
    long BeginTemporary(string parentPath, string name, long identity);

    /// <summary>Forgets a temporary file once it is committed into place or removed.</summary>
    void EndTemporary(long record);
}
