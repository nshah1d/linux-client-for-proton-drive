using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local;

/// <summary>
/// A directory outside every synchronised root that recovered content is written into: a restore from Proton or an
/// export from a recovery area. It is opened once, proved, and then written only relative to its open handle, so
/// nothing done to its path afterwards can redirect a write.
/// </summary>
/// <remarks>
/// <para>
/// Opening refuses a path that is not absolute and canonical, or that reaches the directory through a symbolic link in
/// any component. It then walks up from the opened directory, through each parent's own handle, comparing every
/// directory's device and inode with each registered root's: a destination inside a root is refused even when it is
/// reached through a bind mount or another path the root's own path does not show. A bind mount of a folder inside a
/// root has no root above it to walk to, so the destination's placement on its storage is also compared with each
/// root's. The same walk is made again before every folder it creates and every file it publishes, against the roots as
/// they are then, so a destination moved into a root, or a root registered around it, while a long restore runs is
/// refused before anything lands there. A move made between that walk and the rename that publishes is not fenced,
/// because no rename is conditional on where its directory stands.
/// </para>
/// <para>
/// Every name is one path component and is refused otherwise, so a name carrying a separator, a dot element or a NUL,
/// as a hostile listing might, cannot place anything outside the directory. Folders are created and opened beneath
/// their parent's handle without following a link or crossing a mount. Each file is written through a
/// <see cref="Publication"/>: an owner-only temporary file with a fixed-length hidden name, flushed to storage, checked
/// against the digest the caller expects, given the permissions a new file would get there, and renamed into place
/// without replacing anything. A failure removes the temporary file, so no partial plaintext is left under a name of
/// its own.
/// </para>
/// </remarks>
public sealed class ConfinedDestination : IDisposable
{
    private readonly SafeFileHandle _directory;
    private readonly IEnumerable<string> _roots;

    private ConfinedDestination(SafeFileHandle directory, string path, IEnumerable<string> roots)
    {
        _directory = directory;
        _roots = roots;
        Path = path;
    }

    /// <summary>Gets the path the directory had when it was opened or created, for reporting only.</summary>
    public string Path { get; }

    /// <summary>
    /// Opens an existing directory to write into, proved to lie outside every one of the given roots. The roots are read
    /// again at every later proof, so an enumeration over the registry covers roots registered while the directory is open.
    /// </summary>
    /// <exception cref="RecoveryActionException">The path is unusable, reached through a link, or inside a root.</exception>
    public static ConfinedDestination Open(string path, IEnumerable<string> roots)
    {
        var canonical = path == "/" || (System.IO.Path.IsPathFullyQualified(path) && System.IO.Path.GetFullPath(path) == path && !path.EndsWith('/'));
        if (!canonical)
        {
            throw new RecoveryActionException("invalid_destination", "Choose a full path to an existing folder, without . or ..");
        }

        SafeFileHandle directory;
        try
        {
            directory = Linux.OpenAt(null, path, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveNoLinks);
        }
        catch (LinuxCallException exception)
        {
            throw new RecoveryActionException("invalid_destination", exception.Errno switch
            {
                Linux.ENOENT => "The destination folder doesn't exist, or the service can't access this location",
                Linux.ELOOP or Linux.ENOTDIR => "The destination path contains a symbolic link or a file. Choose a path made up only of folders",
                _ => $"Couldn't open the destination folder without following a symbolic link (system error {exception.Errno})",
            });
        }

        try
        {
            RefuseInsideRoots(directory, roots);
        }
        catch
        {
            directory.Dispose();
            throw;
        }

        return new ConfinedDestination(directory, path, roots);
    }

    /// <summary>Creates a new folder in this directory and opens it, refusing a name that is taken or not one component.</summary>
    /// <exception cref="RecoveryActionException">The name is refused or already taken.</exception>
    public ConfinedDestination CreateDirectory(string name)
    {
        Validate(name);
        RefuseInsideRoots(_directory, _roots);
        try
        {
            Linux.MakeDirectory(_directory, name, FilePermissions.ForNewFolder(_directory));
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
        {
            throw new RecoveryActionException("destination_occupied", $"{System.IO.Path.Combine(Path, name)} already exists. Nothing was replaced");
        }
        catch (LinuxCallException exception)
        {
            throw Failed(name, exception);
        }

        try
        {
            var created = Linux.OpenAt(_directory, name, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, Linux.ResolveConfined);
            Linux.Sync(_directory);
            return new ConfinedDestination(created, System.IO.Path.Combine(Path, name), _roots);
        }
        catch (LinuxCallException exception)
        {
            throw Failed(name, exception);
        }
    }

    /// <summary>
    /// Writes a new file into this directory from what <paramref name="write"/> puts into the stream it is given, and
    /// returns its size and SHA-1. With an expected digest, content that differs is discarded and refused.
    /// </summary>
    /// <exception cref="RecoveryActionException">The name is refused or taken, or the content differs from the expected digest.</exception>
    public async Task<(long Bytes, ReadOnlyMemory<byte> Sha1)> WriteFileAsync(
        string name,
        Func<Stream, CancellationToken, Task> write,
        ReadOnlyMemory<byte>? expectedSha1,
        CancellationToken cancellationToken)
    {
        Validate(name);
        Publication publication;
        try
        {
            publication = Publication.Begin(_directory, $".~restoring-{Guid.NewGuid():N}");
        }
        catch (LinuxCallException exception)
        {
            throw Failed(name, exception);
        }

        using (publication)
        {
            try
            {
                await using (var stream = new HandleStream(publication.File, writable: true))
                {
                    await write(stream, cancellationToken).ConfigureAwait(false);
                }

                publication.Flush();
                var digest = Sha1.Of(publication.File);
                if (expectedSha1 is { } expected && !digest.Span.SequenceEqual(expected.Span))
                {
                    throw new RecoveryActionException("integrity_failure", $"The exported copy of {name} didn't match the kept file's fingerprint");
                }

                publication.PermitAsNewFile();
                var bytes = RandomAccess.GetLength(publication.File);
                RefuseInsideRoots(_directory, _roots);
                try
                {
                    publication.PublishNew(name);
                }
                catch (LinuxCallException exception) when (exception.Errno == Linux.EEXIST)
                {
                    throw new RecoveryActionException("destination_occupied", $"{System.IO.Path.Combine(Path, name)} already exists. Nothing was replaced");
                }

                publication.FlushDirectory();
                return (bytes, digest);
            }
            catch (LinuxCallException exception)
            {
                throw Failed(name, exception);
            }
        }
    }

    public void Dispose() => _directory.Dispose();

    private RecoveryActionException Failed(string name, LinuxCallException exception) =>
        new("destination_failed", $"Couldn't write {System.IO.Path.Combine(Path, name)}: {exception.Message}");

    /// <summary>Refuses a name that is not exactly one path component Linux can hold.</summary>
    /// <exception cref="RecoveryActionException">The name is refused.</exception>
    public static string Validate(string name)
    {
        try
        {
            return ConfinedRoot.ValidateName(name);
        }
        catch (Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException<long>)
        {
            throw new RecoveryActionException("invalid_name", "Use a single file or folder name of up to 255 bytes, without /, . or .. as the whole name, or a NUL character");
        }
    }

    /// <summary>
    /// Refuses a directory that is, or lies inside, the directory of a registered root: walking up from it through each
    /// parent's own handle, compared by device and inode, and by its placement on its storage, which finds a folder of a
    /// root reached through a bind mount of that folder alone.
    /// </summary>
    private static void RefuseInsideRoots(SafeFileHandle directory, IEnumerable<string> roots)
    {
        var rootIdentities = new HashSet<(ulong Device, ulong Inode)>();
        var rootPlacements = new List<PhysicalPlacement>();
        foreach (var root in roots)
        {
            try
            {
                using var handle = Linux.OpenAt(null, root, Linux.OpenPathOnly | Linux.OpenDirectory, 0);
                var stat = Linux.Stat(handle);
                rootIdentities.Add((stat.Device, stat.Inode));
                if (PhysicalPlacement.Of(handle) is { } placement)
                {
                    rootPlacements.Add(placement);
                }
            }
            catch (LinuxCallException exception) when (exception.Errno is Linux.ENOENT or Linux.ENOTDIR)
            {
                // A root whose directory is absent holds nothing the destination could be inside.
            }
            catch (LinuxCallException exception)
            {
                throw new RecoveryActionException("roots_unreadable", $"Couldn't read the synced folder at {root} to check that the destination is outside it (system error {exception.Errno})");
            }
            catch (IOException exception)
            {
                throw new RecoveryActionException("roots_unreadable", $"Couldn't locate the synced folder at {root} to check that the destination is outside it: {exception.Message}");
            }
        }

        PhysicalPlacement? destination;
        try
        {
            destination = PhysicalPlacement.Of(directory);
        }
        catch (IOException exception)
        {
            throw new RecoveryActionException("destination_unreadable", $"Couldn't locate the destination to check that it is outside every synced folder: {exception.Message}");
        }

        if (destination is not null && rootPlacements.Any(root => root.Holds(destination)))
        {
            throw new RecoveryActionException("destination_inside_root", "Choose a destination outside all synced folders");
        }

        var current = Linux.OpenAt(directory, ".", Linux.OpenPathOnly | Linux.OpenDirectory, 0);
        try
        {
            while (true)
            {
                var stat = Linux.Stat(current);
                if (rootIdentities.Contains((stat.Device, stat.Inode)))
                {
                    throw new RecoveryActionException("destination_inside_root", "Choose a destination outside all synced folders");
                }

                var parent = Linux.OpenAt(current, "..", Linux.OpenPathOnly | Linux.OpenDirectory, 0);
                var parentStat = Linux.Stat(parent);
                if (parentStat.Device == stat.Device && parentStat.Inode == stat.Inode)
                {
                    parent.Dispose();
                    return;
                }

                current.Dispose();
                current = parent;
            }
        }
        finally
        {
            current.Dispose();
        }
    }
}
