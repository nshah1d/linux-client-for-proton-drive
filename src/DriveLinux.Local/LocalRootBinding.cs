using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local;

/// <summary>
/// The storage identity a root was registered with, which recognises the source wherever and however often it is
/// mounted: its absolute path, the inode and generation of its directory, and the <c>f_fsid</c> of the ext4 file system
/// holding it, which must be of the ext4 family.
/// </summary>
/// <remarks>
/// <para>
/// On ext4, <c>f_fsid</c> is the superblock UUID's two halves combined by exclusive or. It stays the same across
/// unmounting, remounting, reboots and a different device number, and changes when the UUID is changed. Two file
/// systems whose UUIDs combine to the same value cannot be told apart by it; for UUIDs generated at random that is as
/// unlikely as guessing a 64-bit value, but it is possible by construction.
/// </para>
/// <para>
/// A block-level copy of the file system carries the same UUID, root inode and generation, so no part of this binding
/// distinguishes a copy from its original. The local client refuses the root while two mounted file systems present
/// its identifier; a copy mounted alone, in place of its original, is accepted as the source.
/// </para>
/// <para>
/// The device number and the mount identifier say which mount instance is in use rather than which source it is, so
/// they are recorded for the work in progress, not here: they change every time a removable drive is mounted again.
/// Other file systems are refused until what their <c>f_fsid</c> means is established, because it differs between
/// them: some derive it from the device number, and some give every mount a new one.
/// </para>
/// </remarks>
public sealed record LocalRootBinding(string Path, long RootNodeId, ulong FileSystemId)
{
    /// <summary>Resolution for the root path itself: any mount may be crossed, but no symlink anywhere in the path.</summary>
    internal const ulong RootPathResolution = 0x02 | 0x04;

    /// <summary>
    /// Reads the binding for an existing directory, refusing a path that is not absolute and canonical, a file system that
    /// cannot give every object a reuse-proof identity, and any file system outside the ext4 family.
    /// </summary>
    /// <exception cref="LocalRootException">The path cannot be bound, with the reason.</exception>
    public static LocalRootBinding Probe(string path)
    {
        if (!System.IO.Path.IsPathFullyQualified(path) || System.IO.Path.GetFullPath(path) != path || (path.Length > 1 && path.EndsWith('/')))
        {
            throw new LocalRootException($"Choose a full folder path without . or .. or a trailing /: {path}");
        }

        SafeFileHandle handle;
        try
        {
            handle = Linux.OpenAt(null, path, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, RootPathResolution);
        }
        catch (LinuxCallException exception)
        {
            throw new LocalRootException(exception.Errno switch
            {
                Linux.ENOENT => "The folder doesn't exist, or the service can't access this location",
                Linux.ELOOP or Linux.ENOTDIR => "The folder path contains a symbolic link or a file. Choose a path made up only of folders",
                _ => $"Couldn't open the folder without following a symbolic link (system error {exception.Errno})",
            }, exception);
        }

        using (handle)
        {
            var stat = Linux.Stat(handle);
            uint generation;
            try
            {
                generation = Linux.Generation(handle);
            }
            catch (LinuxCallException exception) when (exception.Errno is Linux.ENOTTY or Linux.EOPNOTSUPP or Linux.EINVAL)
            {
                throw new LocalRootException("This file system can't reliably identify files after they are deleted and recreated. Choose a supported ext4 folder", exception);
            }

            if (stat.Inode > uint.MaxValue)
            {
                throw new LocalRootException("This file system uses file identifiers this app can't support. Choose a supported ext4 folder");
            }

            var (type, fileSystemId) = Linux.FileSystem(handle);
            if (type != Linux.ExtSuperMagic)
            {
                throw new LocalRootException($"This folder uses file system type 0x{type:x}. Sync supports ext4-family file systems (0xef53) only");
            }

            if (fileSystemId == 0)
            {
                throw new LocalRootException("This file system has no identifier, so sync can't recognise the drive after it is reconnected");
            }

            // A root the process cannot write in, because it is mounted read-only, lies outside the service's writable
            // view or is not the process's to write, would fail every download into it, so it is refused here.
            if (Linux.Writable(handle) is (false, var errno))
            {
                throw new LocalRootException(errno == Linux.EROFS
                    ? "This folder is read-only, or the service can't write to this location. Choose a writable folder"
                    : $"The service can't write to this folder (system error {errno}). Check its permissions");
            }

            return new LocalRootBinding(path, LocalIdentity.Compose(stat.Inode, generation), fileSystemId);
        }
    }
}

/// <summary>A path that cannot be bound as a root, with the reason in the message.</summary>
public sealed class LocalRootException : Exception
{
    public LocalRootException()
    {
    }

    public LocalRootException(string message)
        : base(message)
    {
    }

    public LocalRootException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Object identities the engine sees for local objects.</summary>
public static class LocalIdentity
{
    /// <summary>
    /// Joins a generation number and a 32-bit inode number. ext4 hands a freed inode number to the next object at once
    /// but gives it a new generation, so the pair distinguishes an object from its successor at the same inode.
    /// </summary>
    /// <remarks>The inode number is never zero, so no identity equals the engine's empty value.</remarks>
    public static long Compose(ulong inode, uint generation)
    {
        if (inode is 0 or > uint.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(inode), inode, "The inode number must be between 1 and 2^32 - 1.");
        }

        return (long)(((ulong)generation << 32) | inode);
    }

    /// <summary>
    /// The identity of one name of a file that has several: the first eight bytes of a SHA-256 over the directory's
    /// identity, the file's own and the name. The engine holds one path for each identity, so names that shared the file's
    /// own would read to it as one file moving between them.
    /// </summary>
    /// <remarks>
    /// It is worked out wherever it is needed and stored nowhere, so links cost no memory and no table to keep true. It
    /// rests on those three alone, so it stays the same whatever happens to the file's other names; whether the engine is
    /// given it or the file's own is decided by <see cref="ConfinedRoot.IdentityAt"/>. Two identities meeting by chance is
    /// as unlikely as guessing a 64-bit value.
    /// </remarks>
    /// <param name="directoryId">The identity of the directory holding the name.</param>
    /// <param name="name">The name, which a directory entry holds in at most <see cref="ConfinedRoot.MaxNameBytes"/> bytes.</param>
    /// <param name="objectId">The file's own identity, from <see cref="Compose"/>.</param>
    public static long OfName(long directoryId, string name, long objectId)
    {
        Span<byte> input = stackalloc byte[(2 * sizeof(long)) + ConfinedRoot.MaxNameBytes];
        BinaryPrimitives.WriteInt64LittleEndian(input, directoryId);
        BinaryPrimitives.WriteInt64LittleEndian(input[sizeof(long)..], objectId);
        var length = (2 * sizeof(long)) + Encoding.UTF8.GetBytes(name, input[(2 * sizeof(long))..]);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input[..length], digest);
        return BinaryPrimitives.ReadInt64LittleEndian(digest);
    }
}
