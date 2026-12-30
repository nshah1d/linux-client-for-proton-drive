using System.Text;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Local;

/// <summary>One entry of a root's recovery area: its identity, where the kept object is beneath the root, and its manifest.</summary>
public sealed record RecoveryEntry(string Id, string ObjectPath, RecoveryManifest Manifest);

/// <summary>A recovery action refused or failed, with a stable code a caller can branch on.</summary>
public sealed class RecoveryActionException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>What an export wrote: the path it created, how many files and bytes it copied, and how many entries it left out.</summary>
public sealed record ExportResult(string Path, int Files, long Bytes, int Skipped = 0);

/// <summary>
/// The explicit decisions a person or a script can take on a root's recovery area: list it, copy an entry out, give an
/// entry back to the root as a new object, or discard it for good. Nothing here runs on its own; each is asked for by
/// name.
/// </summary>
/// <remarks>
/// Every action proves the root first and acts only on an entry it can read, so a missing or replaced root offers
/// nothing to act on. An export never overwrites and never writes inside a root. A restore never replaces anything at
/// its target. A discard removes the entry's bytes permanently, which is why it is only ever a named request.
/// </remarks>
public sealed class RecoveryActions
{
    private readonly ConfinedRoot _root;

    internal RecoveryActions(ConfinedRoot root)
    {
        _root = root;
    }

    /// <summary>Every readable entry of the recovery area, oldest first.</summary>
    /// <exception cref="Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException{TId}">The root or its recovery area cannot be read.</exception>
    public IReadOnlyList<RecoveryEntry> Entries()
    {
        using var root = _root.OpenRoot();
        return ConfinedRoot.Guarded(_root.RootId, () => RecoveryArea.Entries(root.Handle));
    }

    /// <summary>
    /// Copies an entry's object into an existing directory outside every root, under its original name, through a
    /// <see cref="ConfinedDestination"/>. The entry is read only through the verified root's handle, nothing at the
    /// destination is ever replaced, and symlinks and special files inside a directory are not copied.
    /// </summary>
    /// <param name="entryId">The entry's identifier in the recovery area.</param>
    /// <param name="destinationDirectory">The existing directory, outside every root, the object is copied into.</param>
    /// <param name="roots">The paths of every registered root, none of whose directories may hold the destination.</param>
    public ExportResult Export(string entryId, string destinationDirectory, IEnumerable<string> roots)
    {
        var entry = Entry(entryId);
        using var destination = ConfinedDestination.Open(destinationDirectory, roots);
        using var root = _root.OpenRoot();
        var name = Path.GetFileName(entry.ObjectPath);
        var copied = new CopyCount();
        using (var source = Linux.OpenAt(root.Handle, entry.ObjectPath, Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined))
        {
            var stat = Linux.Stat(source);
            if (stat.IsDirectory)
            {
                // An entry deeper than any walk descends is refused before the destination receives anything.
                if (RecoveryArea.NestsDeeperThan(source, RecoveryArea.MaxWalkDepth - 1))
                {
                    throw RecoveryArea.TooDeep();
                }

                using var target = destination.CreateDirectory(name);
                CopyDirectory(source, target, copied, depth: 1);
            }
            else if (stat.IsRegularFile)
            {
                CopyFile(source, destination, name, copied);
            }
            else
            {
                throw new RecoveryActionException("unsupported_object", "This kept item is neither a file nor a folder");
            }
        }

        return new ExportResult(Path.Combine(destination.Path, name), copied.Files, copied.Bytes, copied.Skipped);
    }

    /// <summary>
    /// Gives an entry's object back to the root at a free path, where it synchronises as a new object, and removes the
    /// emptied entry. The path's directory must exist and nothing may already be at the path.
    /// </summary>
    public string Restore(string entryId, string relativeTarget)
    {
        var entry = Entry(entryId);
        using var root = _root.OpenRoot();
        var target = ConfinedRoot.RelativePath(relativeTarget, default);
        if (target.Length == 0 || target.StartsWith(RecoveryArea.FolderName, StringComparison.OrdinalIgnoreCase))
        {
            throw new RecoveryActionException("invalid_target", "Choose a restore location inside the synced folder and outside its kept copies");
        }

        var (parentPath, name) = ConfinedRoot.Split(target);
        ConfinedRoot.ValidateName(name);
        Located parent;
        try
        {
            parent = _root.OpenDirectoryPath(root, parentPath, default);
        }
        catch (FileSystemClientException<long>)
        {
            throw new RecoveryActionException("invalid_target", $"The folder {parentPath} no longer exists inside the synced folder");
        }

        using (parent)
        using (var entryDirectory = Linux.OpenAt(root.Handle, $"{RecoveryArea.FolderName}/{RecoveryArea.EntriesFolderName}/{entry.Id}", Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined))
        {
            try
            {
                Linux.Rename(entryDirectory, Path.GetFileName(entry.ObjectPath), parent.Handle, name, Linux.RenameNoReplace);
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
            {
                throw new RecoveryActionException("path_occupied", $"Something already exists at {target}. Nothing was replaced");
            }

            Linux.Sync(parent.Handle);
        }

        RecoveryArea.RemoveEmptied(root.Handle, entry.Id);
        return target;
    }

    /// <summary>
    /// Every regular file an entry holds, with its own identity, which a move into the area keeps, its size and its SHA-1,
    /// read through the verified root. A file kept under two names is listed at each.
    /// </summary>
    public IReadOnlyList<LocalFileState> Files(string entryId) => _root.DescribeFiles(Entry(entryId).ObjectPath);

    /// <summary>
    /// Removes for good the files of an entry that are each exactly as proved: the same identity, size and SHA-1 as a
    /// file whose copy was proved elsewhere, and open through no other descriptor at the moment it is removed. What is not exactly
    /// as proved stays in the entry, and the entry stays readable under its own name.
    /// </summary>
    /// <param name="entryId">The entry's identifier in the recovery area.</param>
    /// <param name="expectedOriginalPath">The original path the caller believes the entry holds, refused if it differs.</param>
    /// <param name="proved">Each file whose copy was proved, as it stood when the proof began.</param>
    /// <returns>The identities removed, and why the reclaim stopped, or null when the whole entry was removed.</returns>
    public (IReadOnlyList<long> Removed, RecoveryActionException? Stopped) Reclaim(string entryId, string expectedOriginalPath, IReadOnlyCollection<LocalFileState> proved)
    {
        var entry = Entry(entryId);
        if (entry.Manifest.OriginalPath != expectedOriginalPath)
        {
            throw new RecoveryActionException("stale_target", $"This kept copy is for {entry.Manifest.OriginalPath}, but the request named {expectedOriginalPath}. Check the kept copies again");
        }

        using var root = _root.OpenRoot();
        return RecoveryArea.Reclaim(root.Handle, entry.Id, Path.GetFileName(entry.ObjectPath), proved.DistinctBy(file => file.ObjectId).ToDictionary(file => file.ObjectId));
    }

    /// <summary>
    /// Puts back under its own name every entry whose reclaim was interrupted by a stop. A root that cannot be proved now
    /// is left as it is, and its entries are put back at a later start, since nothing reaches its area until it is proved.
    /// </summary>
    public void RestoreInterruptedReclaims()
    {
        VerifiedRoot root;
        try
        {
            root = _root.OpenRoot();
        }
        catch (Exception exception) when (exception is FileSystemClientException<long> or LinuxCallException)
        {
            return;
        }

        using (root)
        {
            RecoveryArea.RestoreInterruptedReclaims(root.Handle);
        }
    }

    /// <summary>Removes an entry and its bytes for good. It is only ever done by name, as an explicit decision.</summary>
    /// <param name="entryId">The entry's identifier in the recovery area.</param>
    /// <param name="expectedOriginalPath">The original path the caller believes the entry holds, refused if it differs.</param>
    public void Discard(string entryId, string expectedOriginalPath)
    {
        var entry = Entry(entryId);
        if (entry.Manifest.OriginalPath != expectedOriginalPath)
        {
            throw new RecoveryActionException("stale_target", $"This kept copy is for {entry.Manifest.OriginalPath}, but the request named {expectedOriginalPath}. Check the kept copies again");
        }

        using var root = _root.OpenRoot();
        RecoveryArea.Discard(root.Handle, entry.Id);
    }

    /// <summary>
    /// Copies the files and folders of an opened directory into a destination folder, beneath both handles. Each level
    /// holds a descriptor on each side, so the depth is bounded here as well as checked before the copy began, since the
    /// entry can deepen in between; such a copy stops at the bound with what was above it copied.
    /// </summary>
    private static void CopyDirectory(SafeFileHandle source, ConfinedDestination target, CopyCount copied, int depth)
    {
        if (depth > RecoveryArea.MaxWalkDepth)
        {
            throw RecoveryArea.TooDeep();
        }

        foreach (var nameBytes in Linux.ReadDirectory(source))
        {
            string name;
            try
            {
                name = ConfinedRoot.StrictUtf8.GetString(nameBytes);
            }
            catch (DecoderFallbackException)
            {
                copied.Skipped++;
                continue;
            }

            if (name is "." or "..")
            {
                continue;
            }

            StatxBuffer entry;
            try
            {
                entry = Linux.StatEntry(source, nameBytes);
            }
            catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
            {
                continue;
            }

            if (entry.IsDirectory)
            {
                using var child = Linux.OpenAt(source, name, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
                using var folder = target.CreateDirectory(name);
                CopyDirectory(child, folder, copied, depth + 1);
            }
            else if (entry.IsRegularFile)
            {
                using var file = Linux.OpenAt(source, name, Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined);
                CopyFile(file, target, name, copied);
            }
            else
            {
                copied.Skipped++;
            }
        }
    }

    /// <summary>Copies one opened file into a destination folder through the confined writer.</summary>
    private static void CopyFile(SafeFileHandle source, ConfinedDestination target, string name, CopyCount copied)
    {
        var (bytes, _) = target.WriteFileAsync(
            name,
            (stream, cancellationToken) =>
            {
                using var reader = new HandleStream(source, writable: false);
                reader.CopyTo(stream);
                return Task.CompletedTask;
            },
            expectedSha1: null,
            CancellationToken.None).GetAwaiter().GetResult();
        copied.Files++;
        copied.Bytes += bytes;
    }

    /// <summary>What an export copied, and how many entries it left out because they were not files or folders or had no valid name.</summary>
    private sealed class CopyCount
    {
        public int Files { get; set; }

        public long Bytes { get; set; }

        public int Skipped { get; set; }
    }

    /// <summary>Whether the recovery area still holds an entry, read through the verified root's handle.</summary>
    /// <exception cref="Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException{TId}">The root or its recovery area cannot be read.</exception>
    public bool Holds(string entryId)
    {
        using var root = _root.OpenRoot();
        return ConfinedRoot.Guarded(_root.RootId, () => RecoveryArea.Find(root.Handle, entryId) is not null);
    }

    private RecoveryEntry Entry(string entryId)
    {
        using var root = _root.OpenRoot();
        return RecoveryArea.Find(root.Handle, entryId) ?? throw new RecoveryActionException("unknown_entry", "Couldn't find this kept copy. It may already have been removed");
    }
}
