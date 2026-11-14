using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>
/// Download receipts for one root: recorded in the operation journal by the local client before each commit, settled
/// once the engine holds the committed file, and resolved when the service starts if a crash fell between a commit and
/// the engine's record of it.
/// </summary>
/// <remarks>
/// <para>
/// The engine commits a download to disk and only then records it. A crash in between leaves a file it does not know at
/// a path where it still expects to download, and the restarted engine would otherwise treat that file as a new local
/// object and keep both under a name-clash or edit-conflict copy. At start, before any pass, a receipt whose file the
/// engine does not hold is resolved so the disk matches what the engine believes: a new file is held back so the engine
/// downloads again and keeps the existing file when the bytes are identical, and a revision is rolled back to the kept
/// previous file so the engine downloads the revision again.
/// </para>
/// <para>
/// Both resolutions act only while the path still holds exactly the committed identity and digest. Anything else means
/// the file changed after the commit, and the engine's own handling of a local change keeps every version.
/// </para>
/// <para>
/// A revision whose replaced file was kept as an edit-conflict sibling records that conflict when its receipt settles,
/// in the same transaction, naming the original path, the sibling and its identity, the remote object the engine maps
/// the new file to, and the SHA-1 of both versions. A revision rolled back at start records nothing, because the sibling went back to the path and the engine
/// downloads the revision again.
/// </para>
/// </remarks>
internal sealed class LocalCommitReceipts(OperationJournal journal, int rootId, TimeProvider time) : ILocalCommitLog
{
    /// <summary>The volume the local client reports its identities under.</summary>
    public const int LocalVolumeId = 1;

    /// <summary>The kind of conflict recorded when a download kept the file it replaced as an edit-conflict sibling.</summary>
    public const string EditConflictKind = "edit-conflict";

    /// <summary>Records a commit before it happens; a receipt that cannot be written refuses the commit for a retry.</summary>
    public long Record(LocalCommit commit)
    {
        try
        {
            return journal.LocalCommits.Record(rootId, commit, time.GetUtcNow());
        }
        catch (Exception exception) when (exception is not FileSystemClientException and not OperationCanceledException)
        {
            throw new FileSystemClientException<long>("Couldn't save the download's completion record. The downloaded file won't be put in place", FileSystemErrorCode.LocalStorageError, commit.NewIdentity, exception);
        }
    }

    public void MovePrevious(long receipt, string previousName) => journal.LocalCommits.MovePrevious(receipt, previousName);

    public void RecordPreviousChanged(long receipt, long changed) => journal.LocalCommits.RecordPreviousChanged(receipt, changed);

    public long BeginTemporary(string parentPath, string name, long identity) => journal.LocalCommits.BeginTemporary(rootId, parentPath, name, identity, time.GetUtcNow());

    public void EndTemporary(long record) => journal.LocalCommits.EndTemporary(record);

    /// <summary>
    /// Removes every temporary file a download began and a crash left behind, when the name still holds the very file it
    /// began, and forgets each. Asked at start, after receipts are resolved and before the engine runs.
    /// </summary>
    public void RemoveAbandonedTemporaries(DownloadReceipts local)
    {
        foreach (var (record, parentPath, name, identity) in journal.LocalCommits.OpenTemporaries(rootId))
        {
            local.RemoveAbandonedTemporary(parentPath, name, identity);
            journal.LocalCommits.EndTemporary(record);
        }
    }

    /// <summary>
    /// After a pass that settled, settles every receipt whose file the engine holds, or whose path no longer holds the
    /// committed file, and removes the kept previous files they leave.
    /// </summary>
    public void SettleHeld(DownloadReceipts local, Func<long, bool> engineKnows, Func<long, string?> remoteIdentityOf)
    {
        foreach (var (receipt, commit) in journal.LocalCommits.Unsettled(rootId))
        {
            if ((engineKnows(commit.NewIdentity) || !local.HoldsCommitted(commit)) && SettleKeptPrevious(local, receipt, commit) is { } settled)
            {
                Settle(local, receipt, settled, siblingStands: true, remoteIdentityOf);
            }
        }
    }

    /// <summary>
    /// Resolves every unsettled receipt before the engine runs, returning the paths to hold back for adoption.
    /// </summary>
    public IReadOnlyList<string> RecoverAtStart(DownloadReceipts local, Func<long, bool> engineKnows, Func<long, string?> remoteIdentityOf)
    {
        var holds = new List<string>();
        foreach (var (receipt, commit) in journal.LocalCommits.Unsettled(rootId))
        {
            var siblingStands = true;
            var settled = commit;
            if (engineKnows(commit.NewIdentity))
            {
                if (SettleKeptPrevious(local, receipt, commit) is not { } kept)
                {
                    continue;
                }

                settled = kept;
            }
            else if (commit.Kind == LocalCommitKind.NewFile && local.HoldsCommitted(commit))
            {
                holds.Add(PathOf(commit.ParentPath, commit.Name));
            }
            else if (commit.Kind == LocalCommitKind.Revision)
            {
                var rollBack = local.RollBackRevision(commit);
                if (rollBack == RollBackOutcome.TryAgain)
                {
                    continue;
                }

                siblingStands = rollBack == RollBackOutcome.LeftStanding;
            }

            Settle(local, receipt, settled, siblingStands, remoteIdentityOf);
        }

        return holds;
    }

    /// <summary>
    /// Settles the kept previous file of a receipt, and returns the commit as it now stands, or null while a process holds
    /// the file, which leaves the receipt open for a later pass. A file preserved under an edit-conflict name becomes the
    /// commit's kept sibling, so settling the receipt records the conflict.
    /// </summary>
    private LocalCommit? SettleKeptPrevious(DownloadReceipts local, long receipt, LocalCommit commit)
    {
        var (outcome, preservedAs) = local.SettleKeptPrevious(commit);
        if (outcome == KeptPreviousOutcome.InUse)
        {
            return null;
        }

        if (preservedAs is null)
        {
            return commit;
        }

        journal.LocalCommits.MovePrevious(receipt, preservedAs);
        return commit with { PreviousName = preservedAs };
    }

    private static string PathOf(string parentPath, string name) => parentPath.Length == 0 ? name : $"{parentPath}/{name}";

    /// <summary>Settles a receipt, recording its edit conflict with it when the commit left a sibling that still stands.</summary>
    private void Settle(DownloadReceipts local, long receipt, LocalCommit commit, bool siblingStands, Func<long, string?> remoteIdentityOf)
    {
        if (siblingStands && commit.KeptAsSibling)
        {
            var siblingSha1 = local.DigestOf(commit.ParentPath, commit.PreviousName!, commit.PreviousIdentity!.Value);
            var facts = new ConflictFacts(
                EditConflictKind,
                PathOf(commit.ParentPath, commit.Name),
                PathOf(commit.ParentPath, commit.PreviousName!),
                remoteIdentityOf(commit.NewIdentity) ?? string.Empty,
                commit.PreviousIdentity,
                siblingSha1 is { } sha1 ? Convert.ToHexStringLower(sha1.Span) : null,
                Convert.ToHexStringLower(commit.Sha1),
                [ConflictActions.KeepBoth]);
            journal.LocalCommits.SettleWithConflict(receipt, rootId, facts, time.GetUtcNow());
        }
        else
        {
            journal.LocalCommits.Settle(receipt);
        }
    }
}
