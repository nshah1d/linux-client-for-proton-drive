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
/// verified root; anything else at the name is left exactly as it is, because someone changed it after the download. The
/// one exception is a hidden name a receipt keeps a file under, where nothing could be found again.
/// </remarks>
public sealed class DownloadReceipts
{
    private readonly ConfinedRoot _root;
    private readonly Func<long, string?> _pathOf;

    /// <param name="root">The root's storage, through which every file a receipt names is reached.</param>
    /// <param name="pathOf">The path the watcher has for the directory with an identity, or null where it has none.</param>
    internal DownloadReceipts(ConfinedRoot root, Func<long, string?> pathOf)
    {
        _root = root;
        _pathOf = pathOf;
    }

    /// <summary>
    /// A revision's receipt with the path its directory has now. A directory keeps its identity when it is renamed or
    /// moved, and takes the replaced file kept in it along, so where the recorded path no longer leads to it, or leads to
    /// another in its place, the receipt follows it to where the watcher holds it. A new file's receipt keeps nothing in its
    /// directory and is returned as it is, as is one that never recorded its directory.
    /// </summary>
    /// <returns>
    /// The receipt, or null while its directory cannot be found. One moved out of the root, or into a name no watch can be
    /// placed on, may come back with the kept file still in it, and nothing tells it from one deleted, so such a receipt
    /// stays open for as long as that lasts.
    /// </returns>
    public LocalCommit? FollowDirectory(LocalCommit commit)
    {
        if (commit is not { Kind: LocalCommitKind.Revision, ParentIdentity: { } directory } || LeadsTo(commit.ParentPath, directory))
        {
            return commit;
        }

        return _pathOf(directory) is { } path && LeadsTo(path, directory) ? commit with { ParentPath = path } : null;
    }

    /// <summary>Opens a receipt's directory at the path the receipt names. Another directory that took the path counts as none there.</summary>
    private Located OpenDirectoryOf(LocalCommit commit, VerifiedRoot root)
    {
        var opened = _root.OpenDirectoryPath(root, commit.ParentPath, default);
        if (commit.ParentIdentity is { } directory && opened.Id != directory)
        {
            opened.Dispose();
            throw ConfinedRoot.Failure(FileSystemErrorCode.DirectoryNotFound, directory, "Another folder is at this path");
        }

        return opened;
    }

    /// <summary>Whether a path beneath the root leads to the directory with an identity.</summary>
    private bool LeadsTo(string path, long directory)
    {
        try
        {
            using var root = _root.OpenRoot();
            using var opened = _root.OpenDirectoryPath(root, path, default);
            return opened.Id == directory;
        }
        catch (Exception exception) when (exception is FileSystemClientException<long> or LinuxCallException)
        {
            return false;
        }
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
    /// The identity the engine holds a committed file under: the file's own, or that of the committed name, which it takes
    /// when another name of the file has been made since.
    /// </summary>
    /// <param name="commit">The receipt of the file's commit.</param>
    /// <param name="engineKnows">Whether the engine holds an object of an identity, at a name where one is given; what it throws passes through.</param>
    /// <returns>The identity held, or null when the engine holds neither or the folder of the committed name cannot be opened.</returns>
    public long? HeldIdentity(LocalCommit commit, Func<long, string?, bool> engineKnows) => HeldAt(commit, commit.NewIdentity, name: null, engineKnows);

    /// <summary>
    /// Whether the engine holds the file a revision replaced at the name it was replaced at, as it does until it records the
    /// revision, under either identity the file can have there. An engine whose state was rebuilt holds it no more, and one
    /// that met the file at the name of its conflict copy does not expect it back.
    /// </summary>
    /// <param name="commit">The receipt of the revision's commit.</param>
    /// <param name="engineKnows">Whether the engine holds an object of an identity, at a name where one is given; what it throws passes through.</param>
    public bool ExpectsPrevious(LocalCommit commit, Func<long, string?, bool> engineKnows) =>
        commit.PreviousIdentity is { } previous && HeldAt(commit, previous, commit.Name, engineKnows) is not null;

    /// <summary>The identity the engine holds a file of a receipt under, its own or that of the receipt's name, or null where it holds neither.</summary>
    private long? HeldAt(LocalCommit commit, long identity, string? name, Func<long, string?, bool> engineKnows)
    {
        if (engineKnows(identity, name))
        {
            return identity;
        }

        try
        {
            using var root = _root.OpenRoot();
            using var parent = OpenDirectoryOf(commit, root);
            var byName = LocalIdentity.OfName(parent.Id, commit.Name, identity);
            return engineKnows(byName, name) ? byName : null;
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
            using var parent = OpenDirectoryOf(commit, root);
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
    /// holds exactly the committed file and the kept name the previous one. The committed file then stands at the kept name
    /// and is removed from it as <see cref="RemoveCommittedFromKeptName"/> describes, which also finishes a rollback that was
    /// stopped between the two.
    /// </summary>
    public RollBackOutcome RollBackRevision(LocalCommit commit)
    {
        if (commit is not { Kind: LocalCommitKind.Revision, PreviousIdentity: { } previousIdentity, PreviousName: { } previousName })
        {
            return RollBackOutcome.LeftStanding;
        }

        if (HoldsCommitted(commit))
        {
            try
            {
                using var root = _root.OpenRoot();
                using var parent = OpenDirectoryOf(commit, root);
                using (_root.OpenChild(root, parent, commit.ParentPath, previousName, previousIdentity, expectDirectory: false, ownsParent: false))
                {
                    // Proves the previous file is still where the commit left it.
                }

                Linux.Rename(parent.Handle, previousName, parent.Handle, commit.Name, Linux.RenameExchange);
            }
            catch (FileSystemClientException<long> exception)
            {
                return RollBackAfter(commit, exception.ErrorCode);
            }
            catch (LinuxCallException exception)
            {
                return RollBackAfter(commit, ConfinedRoot.CodeFor(exception.Errno));
            }
        }

        return RemoveCommittedFromKeptName(commit, previousName);
    }

    /// <summary>What a failure undoing a revision leaves to do, by the rule a kept file's failures follow.</summary>
    private static RollBackOutcome RollBackAfter(LocalCommit commit, FileSystemErrorCode code) =>
        AfterFailure(commit, code) == KeptPreviousOutcome.Done ? RollBackOutcome.LeftStanding : RollBackOutcome.TryAgain;

    /// <summary>Removes a name from a directory; a test puts a failure in its place.</summary>
    internal Action<SafeFileHandle, string> Unlink { get; set; } = (parent, name) => Linux.Unlink(parent, name, directory: false);

    /// <summary>
    /// Finishes a rollback after its exchange: the committed file then stands at the kept name, which the engine and the
    /// watcher ignore, so nothing else would ever remove it. Only that very file, with the bytes the download committed, is
    /// removed; that file with any other bytes goes back into the tree under an edit-conflict name. Either is decided under a
    /// write lease, as <see cref="SettleKeptPrevious"/> does, since a process that opened the file while it stood at the path
    /// may yet write to it.
    /// </summary>
    /// <returns>Rolled back when this removes that file, left standing when the name holds anything else or nothing, and try again while a process holds the file or when a failure that may pass stopped it.</returns>
    private RollBackOutcome RemoveCommittedFromKeptName(LocalCommit commit, string keptName)
    {
        try
        {
            using var root = _root.OpenRoot();
            using var parent = OpenDirectoryOf(commit, root);
            using var file = _root.OpenChild(root, parent, commit.ParentPath, keptName, commit.NewIdentity, expectDirectory: false, ownsParent: false);
            if (!Linux.TryWriteLease(file.Handle))
            {
                return RollBackOutcome.TryAgain;
            }

            try
            {
                if (!Sha1.Of(file.Handle).Span.SequenceEqual(commit.Sha1))
                {
                    // Written to since the commit, so these bytes are nobody's copy.
                    Preserve(parent, keptName, commit.Name);
                    return RollBackOutcome.LeftStanding;
                }

                if (!Linux.HoldsWriteLease(file.Handle))
                {
                    return RollBackOutcome.TryAgain;
                }

                Unlink(parent.Handle, keptName);
                Linux.Sync(parent.Handle);
                return RollBackOutcome.RolledBack;
            }
            finally
            {
                Linux.ReleaseLease(file.Handle);
            }
        }
        catch (FileSystemClientException<long> exception)
        {
            return RollBackAfter(commit, exception.ErrorCode);
        }
        catch (LinuxCallException exception)
        {
            return RollBackAfter(commit, ConfinedRoot.CodeFor(exception.Errno));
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
    /// under an edit-conflict name, where it synchronises as a file of its own. That holds for a file with another name as
    /// well: what was written to it stands there too, but the name may be one nothing synchronises.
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
            using var parent = OpenDirectoryOf(commit, root);
            using var kept = _root.OpenChild(root, parent, commit.ParentPath, previousName, previousIdentity, expectDirectory: false, ownsParent: false);
            if (!Linux.TryWriteLease(kept.Handle))
            {
                return (KeptPreviousOutcome.InUse, null);
            }

            try
            {
                var stat = Linux.Stat(kept.Handle);
                // A receipt with a size and no status change time was stopped between the exchange and that record, or is of
                // a file the engine asked to keep whose copy could not be named, so nothing shows Proton holds what the file
                // does. A recorded time that has moved is a write, or another name of the file made, replaced or removed.
                // The receipt's digest of what it held then answers, and a file whose receipt has none is kept. The file's
                // baseline never answers: a listing at any name of the file, this one or one nothing synchronises, moves it
                // on to what the file holds now.
                if (commit.PreviousSize is { } size
                    && ((long)stat.Size != size
                        || (stat.ModifiedSeconds * 1_000_000_000) + stat.ModifiedNanoseconds != commit.PreviousModified
                        || commit.PreviousChanged is not { } changed
                        || ((stat.ChangedSeconds * 1_000_000_000) + stat.ChangedNanoseconds != changed
                            && !(commit.PreviousSha1 is { } held && Sha1.Of(kept.Handle).Span.SequenceEqual(held)))))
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
            return (RemoveCommittedFromKeptName(commit, previousName) == RollBackOutcome.TryAgain ? KeptPreviousOutcome.InUse : GiveBackSave(commit, previousName), null);
        }
        catch (FileSystemClientException<long> exception)
        {
            return (AfterFailure(commit, exception.ErrorCode), null);
        }
        catch (LinuxCallException exception)
        {
            return (AfterFailure(commit, ConfinedRoot.CodeFor(exception.Errno)), null);
        }
    }

    /// <summary>
    /// Gives back a file at a kept name that is neither file of its receipt, under an edit-conflict name, where it
    /// synchronises as a file of its own. A program that saves by a rename can put its file at the path after a rollback has
    /// proved the committed one there, and the rollback's exchange then takes that save to the kept name, where nothing else
    /// would find it. A rename leaves the file to a program that has it open.
    /// </summary>
    /// <returns>Done when the kept name holds nothing any more, and in use when a failure that may pass stopped it.</returns>
    private KeptPreviousOutcome GiveBackSave(LocalCommit commit, string keptName)
    {
        try
        {
            using var root = _root.OpenRoot();
            using var parent = OpenDirectoryOf(commit, root);
            Preserve(parent, keptName, commit.Name);
            return KeptPreviousOutcome.Done;
        }
        catch (FileSystemClientException<long> exception)
        {
            return AfterFailure(commit, exception.ErrorCode);
        }
        catch (LinuxCallException exception)
        {
            return AfterFailure(commit, ConfinedRoot.CodeFor(exception.Errno));
        }
    }

    /// <summary>
    /// What a failure settling a kept file leaves to do. A file gone or replaced has nothing to settle, and a file system
    /// offering no lease never will. A directory that is not at the receipt's path holds the kept file wherever it is, so
    /// only a receipt that never recorded its directory ends with it. Any other failure may pass, a refused permission among
    /// them, and a file that has changed must not be left unseen, so its receipt stays open and each later pass tries it
    /// again.
    /// </summary>
    internal static KeptPreviousOutcome AfterFailure(LocalCommit commit, FileSystemErrorCode code) => code switch
    {
        FileSystemErrorCode.DirectoryNotFound when commit.ParentIdentity is not null => KeptPreviousOutcome.InUse,
        FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound or FileSystemErrorCode.IdentityMismatch or FileSystemErrorCode.InvalidName => KeptPreviousOutcome.Done,
        _ => KeptPreviousOutcome.InUse,
    };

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

                // The receipt is settled next, on storage that may be another drive's. A power cut that undid the rename
                // and not the settling would leave the file under its hidden name with nothing to find it by.
                Linux.Sync(parent.Handle);
                return conflictName;
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
            {
                // The random suffix collided with an existing name; another is drawn.
            }
        }
    }
}
