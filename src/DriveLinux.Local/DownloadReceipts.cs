using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Local;

/// <summary>
/// What settles a download after a crash or once the engine holds it: whether a name still holds what a download
/// committed, undoing a committed revision the engine never recorded, and removing a temporary or kept previous file.
/// </summary>
/// <remarks>
/// Each acts only when the name still holds the very object its receipt or record names, proved by identity through the
/// verified root; anything else at the name is left exactly as it is, because someone changed it after the download.
/// </remarks>
public sealed class DownloadReceipts
{
    private readonly ConfinedRoot _root;

    internal DownloadReceipts(ConfinedRoot root)
    {
        _root = root;
    }

    /// <summary>The SHA-1 of the file at a name in a directory of the root, or null when the name no longer holds the object with that identity.</summary>
    public ReadOnlyMemory<byte>? DigestOf(string parentPath, string name, long identity)
    {
        try
        {
            using var root = _root.OpenRoot();
            using var parent = _root.OpenDirectoryPath(root, parentPath, default);
            using var file = _root.OpenChild(root, parent, parentPath, name, identity, expectDirectory: false, ownsParent: false);
            return Sha1.Of(file.Handle);
        }
        catch (FileSystemClientException<long>)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the file at a path is the one a download committed: the same identity and the same SHA-1. Anything else
    /// at the path means someone changed it after the commit.
    /// </summary>
    public bool HoldsCommitted(LocalCommit commit)
    {
        try
        {
            using var root = _root.OpenRoot();
            using var parent = _root.OpenDirectoryPath(root, commit.ParentPath, default);
            using var file = _root.OpenChild(root, parent, commit.ParentPath, commit.Name, commit.NewIdentity, expectDirectory: false, ownsParent: false);
            return Sha1.Of(file.Handle).Span.SequenceEqual(commit.Sha1);
        }
        catch (FileSystemClientException<long>)
        {
            return false;
        }
    }

    /// <summary>
    /// Undoes a committed revision the engine never recorded: the kept previous file goes back to the path and the
    /// committed file, whose bytes are the remote revision's, is removed. That exchange happens only while the path still
    /// holds exactly the committed file and the kept name the previous one. Where the path no longer holds the committed
    /// file, a rollback stopped between its exchange and its removal is finished at the kept name instead, as
    /// <see cref="RemoveCommittedFromKeptName"/> describes.
    /// </summary>
    public RollBackOutcome RollBackRevision(LocalCommit commit)
    {
        if (commit is not { Kind: LocalCommitKind.Revision, PreviousIdentity: { } previousIdentity, PreviousName: { } previousName })
        {
            return RollBackOutcome.LeftStanding;
        }

        if (!HoldsCommitted(commit))
        {
            return RemoveCommittedFromKeptName(commit, previousName);
        }

        try
        {
            using var root = _root.OpenRoot();
            using var parent = _root.OpenDirectoryPath(root, commit.ParentPath, default);
            using (_root.OpenChild(root, parent, commit.ParentPath, previousName, previousIdentity, expectDirectory: false, ownsParent: false))
            {
                // Proves the previous file is still where the commit left it.
            }

            Linux.Rename(parent.Handle, previousName, parent.Handle, commit.Name, Linux.RenameExchange);
            using (_root.OpenChild(root, parent, commit.ParentPath, previousName, commit.NewIdentity, expectDirectory: false, ownsParent: false))
            {
                // Proves the exchange put the committed file at the kept name before it is removed.
            }

            Unlink(parent.Handle, previousName);
            Linux.Sync(parent.Handle);
            return RollBackOutcome.RolledBack;
        }
        catch (FileSystemClientException<long> exception)
        {
            return RollBackAfter(exception.ErrorCode);
        }
        catch (LinuxCallException exception)
        {
            return RollBackAfter(ConfinedRoot.CodeFor(exception.Errno));
        }
    }

    /// <summary>What a failure undoing a revision leaves to do, by the rule a kept file's failures follow.</summary>
    private static RollBackOutcome RollBackAfter(FileSystemErrorCode code) =>
        AfterFailure(code) == KeptPreviousOutcome.Done ? RollBackOutcome.LeftStanding : RollBackOutcome.TryAgain;

    /// <summary>Removes a name from a directory; a test puts a failure in its place.</summary>
    internal Action<SafeFileHandle, string> Unlink { get; set; } = (parent, name) => Linux.Unlink(parent, name, directory: false);

    /// <summary>
    /// Finishes a rollback that was stopped between its exchange and its removal: the committed file then stands at the kept
    /// name, which the engine and the watcher ignore, so nothing else would ever remove it. Only that very file, with the
    /// bytes the download committed, is removed; that file with any other bytes goes back into the tree under an
    /// edit-conflict name.
    /// </summary>
    /// <returns>Rolled back when this removes that file, left standing when the name holds anything else or nothing, and try again when a failure that may pass stopped it.</returns>
    private RollBackOutcome RemoveCommittedFromKeptName(LocalCommit commit, string keptName)
    {
        try
        {
            using var root = _root.OpenRoot();
            using var parent = _root.OpenDirectoryPath(root, commit.ParentPath, default);
            using var file = _root.OpenChild(root, parent, commit.ParentPath, keptName, commit.NewIdentity, expectDirectory: false, ownsParent: false);
            if (!Sha1.Of(file.Handle).Span.SequenceEqual(commit.Sha1))
            {
                // Written to since the commit, so these bytes are nobody's copy.
                Preserve(parent, keptName, commit.Name);
                return RollBackOutcome.LeftStanding;
            }

            Unlink(parent.Handle, keptName);
            Linux.Sync(parent.Handle);
            return RollBackOutcome.RolledBack;
        }
        catch (FileSystemClientException<long> exception)
        {
            return RollBackAfter(exception.ErrorCode);
        }
        catch (LinuxCallException exception)
        {
            return RollBackAfter(ConfinedRoot.CodeFor(exception.Errno));
        }
    }

    /// <summary>
    /// Removes a temporary file a download left behind, only when the name still holds that very file; anything else at
    /// the name, or nothing, is left as it is.
    /// </summary>
    public void RemoveAbandonedTemporary(string parentPath, string name, long identity)
    {
        if (!name.StartsWith(".~", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            using var root = _root.OpenRoot();
            using var parent = _root.OpenDirectoryPath(root, parentPath, default);
            using (_root.OpenChild(root, parent, parentPath, name, identity, expectDirectory: false, ownsParent: false))
            {
                // Proves the name still holds the temporary file the download began and nothing else.
            }

            Linux.Unlink(parent.Handle, name, directory: false);
        }
        catch (Exception exception) when (exception is FileSystemClientException<long> or LinuxCallException)
        {
            // Already gone, committed into place, or replaced; nothing else is touched.
        }
    }

    /// <summary>
    /// Settles a revision's kept previous file once the engine holds the revision. A process that had the file open before
    /// it was replaced can still write into it, and those bytes are neither the revision nor ever uploaded, so it is removed
    /// only under a write lease, which the kernel grants only while nothing else has it open or mapped, and only when it is
    /// as it was replaced. While something holds it the receipt stays open; a file that has changed goes back into the tree
    /// under an edit-conflict name, where it synchronises as a file of its own.
    /// </summary>
    /// <returns>What happened, and the name a changed file now stands under.</returns>
    public (KeptPreviousOutcome Outcome, string? PreservedAs) SettleKeptPrevious(LocalCommit commit)
    {
        if (commit is not { Kind: LocalCommitKind.Revision, PreviousIdentity: { } previousIdentity, PreviousName: { } previousName }
            || !previousName.StartsWith(".~", StringComparison.Ordinal))
        {
            return (KeptPreviousOutcome.Done, null);
        }

        try
        {
            using var root = _root.OpenRoot();
            using var parent = _root.OpenDirectoryPath(root, commit.ParentPath, default);
            using var kept = _root.OpenChild(root, parent, commit.ParentPath, previousName, previousIdentity, expectDirectory: false, ownsParent: false);
            if (!Linux.TryWriteLease(kept.Handle))
            {
                return (KeptPreviousOutcome.InUse, null);
            }

            try
            {
                var stat = Linux.Stat(kept.Handle);
                // A receipt with a size and no status change time was stopped between the exchange and that record, so
                // nothing shows the file is as it was replaced.
                if (commit.PreviousSize is { } size
                    && ((long)stat.Size != size
                        || (stat.ModifiedSeconds * 1_000_000_000) + stat.ModifiedNanoseconds != commit.PreviousModified
                        || commit.PreviousChanged is not { } changed
                        || (stat.ChangedSeconds * 1_000_000_000) + stat.ChangedNanoseconds != changed))
                {
                    return (KeptPreviousOutcome.Preserved, Preserve(parent, previousName, commit.Name));
                }

                if (!Linux.HoldsWriteLease(kept.Handle))
                {
                    return (KeptPreviousOutcome.InUse, null);
                }

                Linux.Unlink(parent.Handle, previousName, directory: false);
                return (KeptPreviousOutcome.Done, null);
            }
            finally
            {
                Linux.ReleaseLease(kept.Handle);
            }
        }
        catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.IdentityMismatch)
        {
            // Another file at the kept name may be the committed one, which a rollback a failure stopped left there.
            return (RemoveCommittedFromKeptName(commit, previousName) == RollBackOutcome.TryAgain ? KeptPreviousOutcome.InUse : KeptPreviousOutcome.Done, null);
        }
        catch (FileSystemClientException<long> exception)
        {
            return (AfterFailure(exception.ErrorCode), null);
        }
        catch (LinuxCallException exception)
        {
            return (AfterFailure(ConfinedRoot.CodeFor(exception.Errno)), null);
        }
    }

    /// <summary>
    /// What a failure settling a kept file leaves to do. A file gone or replaced has nothing to settle, and a file system
    /// offering no lease never will. Any other failure may pass, a refused permission among them, and a file that has
    /// changed must not be left unseen, so its receipt stays open and each later pass tries it again.
    /// </summary>
    internal static KeptPreviousOutcome AfterFailure(FileSystemErrorCode code) =>
        code is FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound or FileSystemErrorCode.IdentityMismatch or FileSystemErrorCode.InvalidName
            ? KeptPreviousOutcome.Done
            : KeptPreviousOutcome.InUse;

    /// <summary>Renames a kept file to an edit-conflict name of the file it was replaced at, drawing another name if the random suffix collides.</summary>
    private static string Preserve(Located parent, string keptName, string originalName)
    {
        var names = new FittedNameFactory<long>(LinuxFileSystemClient.EditConflictNamePattern);
        while (true)
        {
            var conflictName = names.GetName(LinuxFileSystemClient.FileNode(originalName));
            try
            {
                Linux.Rename(parent.Handle, keptName, parent.Handle, conflictName, Linux.RenameNoReplace);
                return conflictName;
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
            {
                // The random suffix collided with an existing name; another is drawn.
            }
        }
    }
}
