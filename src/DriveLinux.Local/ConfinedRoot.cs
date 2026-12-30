using System.Text;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Local;

/// <summary>
/// One root's storage, reached only through handles: the root opened afresh and proved to be the registered storage on
/// the mount work was verified on, and every object beneath it opened relative to its parent's handle with no symlink,
/// no magic link and no mount crossing, then checked to be the identity the caller expects.
/// </summary>
/// <remarks>
/// <para>
/// Every component that touches a root's files goes through it: the engine's local client, the watcher, the recovery
/// area and the download receipts. A path is only ever a description of where to look; what is acted on is the object
/// a handle proved, so a path changed after the proof cannot redirect anything.
/// </para>
/// <para>
/// Failures are raised as the engine contract's <see cref="FileSystemClientException{TId}"/>, with codes chosen as
/// Proton's Windows client chooses them: a missing object is <see cref="FileSystemErrorCode.PathNotFound"/> and a missing
/// directory on the way to it is <see cref="FileSystemErrorCode.DirectoryNotFound"/>, so the engine re-reads the parent
/// rather than concluding a deletion from a lookup.
/// </para>
/// </remarks>
internal sealed class ConfinedRoot
{
    internal static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The longest name a Linux directory entry holds, in bytes of UTF-8.</summary>
    internal const int MaxNameBytes = 255;

    private readonly LocalRootBinding _binding;
    private readonly uint _effectiveUser = Linux.EffectiveUser();
    private readonly object _mountGate = new();
    private MountInstance? _pinnedMount;
    private long _storageRefusals;

    public ConfinedRoot(LocalRootBinding binding, CoverageReport coverage)
    {
        _binding = binding;
        Coverage = coverage;
    }

    /// <summary>Gets where objects the client cannot represent, such as a mount inside the root, are recorded.</summary>
    public CoverageReport Coverage { get; }

    /// <summary>Gets the identity of the root directory.</summary>
    public long RootId => _binding.RootNodeId;

    /// <summary>
    /// Gets how many times the root was found not to be the registered storage on the mount work was verified on, by a
    /// check or by a request refused for it. Work that sees the count move has lost its root and stops.
    /// </summary>
    public long StorageRefusals => Interlocked.Read(ref _storageRefusals);

    /// <summary>The mount the work in progress was verified on, or null until one is first pinned.</summary>
    public MountInstance? PinnedMount
    {
        get
        {
            lock (_mountGate)
            {
                return _pinnedMount;
            }
        }
    }

    /// <summary>
    /// Records the mount the registered root is reached through now as the one work is verified on. From then on every
    /// request is refused while the root is reached through any other mount, until a mount is pinned again.
    /// </summary>
    /// <exception cref="FileSystemClientException{TId}">The root path does not lead to the registered storage.</exception>
    /// <exception cref="IOException">The root could not be opened or its status read, or the kernel gives no mount identifier it never reuses.</exception>
    public MountInstance PinMount()
    {
        using var root = OpenRegisteredRoot();
        lock (_mountGate)
        {
            _pinnedMount = root.Mount;
        }

        return root.Mount;
    }

    /// <summary>
    /// Proves whether the root path still leads to the registered storage, whether that storage can be told apart from
    /// every other mounted file system, and whether it is still reached through the pinned mount, changing nothing.
    /// </summary>
    public RootCheck CheckRoot()
    {
        var check = Check();
        if (check != RootCheck.Verified)
        {
            Interlocked.Increment(ref _storageRefusals);
        }

        return check;
    }

    private RootCheck Check()
    {
        try
        {
            using var root = OpenRegisteredRoot();
            if (MountTable.AnotherDevicePresents(_binding.FileSystemId, root.Mount.Device))
            {
                return RootCheck.Ambiguous;
            }

            return PinnedMount is { } pinned && pinned != root.Mount ? RootCheck.MountChanged : RootCheck.Verified;
        }
        catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.DirectoryNotFound)
        {
            return RootCheck.Missing;
        }
        catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.IdentityMismatch)
        {
            return RootCheck.Changed;
        }
        catch (LinuxCallException)
        {
            return RootCheck.Unreadable;
        }
    }

    /// <summary>
    /// Opens the root and proves it is the registered storage, reached through the mount the work in progress was
    /// verified on.
    /// </summary>
    internal VerifiedRoot OpenRoot()
    {
        VerifiedRoot root;
        try
        {
            root = OpenRegisteredRoot();
        }
        catch (FileSystemClientException<long> exception) when (exception.ErrorCode is FileSystemErrorCode.DirectoryNotFound or FileSystemErrorCode.IdentityMismatch)
        {
            Interlocked.Increment(ref _storageRefusals);
            throw;
        }

        if (PinnedMount is { } pinned && pinned != root.Mount)
        {
            root.Dispose();
            Interlocked.Increment(ref _storageRefusals);
            throw Failure(FileSystemErrorCode.IdentityMismatch, RootId, "The sync drive was reconnected after this work was checked. The work was stopped");
        }

        return root;
    }

    /// <summary>Whether the root is still the registered storage on the pinned mount, for work that ends without a request.</summary>
    internal bool IsOnPinnedMount()
    {
        try
        {
            OpenRoot().Dispose();
            return true;
        }
        catch (Exception exception) when (exception is FileSystemClientException<long> or LinuxCallException)
        {
            return false;
        }
    }

    /// <summary>Opens the root and proves it is the registered storage, through whichever mount reaches it now.</summary>
    private VerifiedRoot OpenRegisteredRoot()
    {
        SafeFileHandle handle;
        try
        {
            handle = Linux.OpenAt(null, _binding.Path, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, LocalRootBinding.RootPathResolution);
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
        {
            throw Failure(FileSystemErrorCode.DirectoryNotFound, RootId, "The synced folder couldn't be found", exception);
        }
        catch (LinuxCallException exception) when (exception.Errno is Linux.ENOTDIR or Linux.ELOOP)
        {
            throw Failure(FileSystemErrorCode.IdentityMismatch, RootId, "The sync path no longer leads to a folder", exception);
        }

        try
        {
            var stat = Linux.Stat(handle);
            if (!TryIdentity(handle, stat, out var identity) || identity != RootId || Linux.FileSystem(handle) != (Linux.ExtSuperMagic, _binding.FileSystemId))
            {
                throw Failure(FileSystemErrorCode.IdentityMismatch, RootId, "The synced folder is on a different drive from the one added");
            }

            if (!stat.HasUniqueMountId)
            {
                throw new LinuxCallException("statx(STATX_MNT_ID_UNIQUE)", Linux.EOPNOTSUPP);
            }

            return new VerifiedRoot(handle, new MountInstance(stat.Device, stat.MountId));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Opens the parent directory named by a path, checking it is the identity the engine expects.</summary>
    internal Located OpenParent(VerifiedRoot root, string parentPath, long expectedParentId)
    {
        var parent = OpenDirectoryPath(root, parentPath, expectedParentId);
        if (expectedParentId != default && parent.Id != expectedParentId)
        {
            parent.Dispose();
            throw Failure(FileSystemErrorCode.IdentityMismatch, expectedParentId, "The parent folder changed since it was checked");
        }

        return parent;
    }

    /// <summary>Opens an entry of an already opened directory and reads its identity.</summary>
    /// <remarks>
    /// <para>
    /// A file is the one expected when the expected identity is its own or that of this name of it. Either proves the
    /// same object, and which of them the engine holds is only a matter of how many names the file had when it was last
    /// described, so a link made or removed since then never refuses a request.
    /// </para>
    /// <para>When <paramref name="ownsParent"/> is set, disposing the result also disposes <paramref name="parent"/>.</para>
    /// </remarks>
    internal Located OpenChild(VerifiedRoot root, Located parent, string parentPath, string name, long expectedId, bool? expectDirectory, bool ownsParent)
    {
        var relativePath = parentPath.Length == 0 ? name : $"{parentPath}/{name}";
        var nameBytes = Encoding.UTF8.GetBytes(name);

        StatxBuffer entry;
        try
        {
            entry = Linux.StatEntry(parent.Handle, nameBytes);
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
        {
            throw Failure(FileSystemErrorCode.PathNotFound, expectedId, "No item exists at this path", exception);
        }

        if (!entry.IsDirectory && !entry.IsRegularFile)
        {
            throw Failure(FileSystemErrorCode.PathNotFound, expectedId, "This path leads to a symbolic link or special file, which can't sync");
        }

        if (entry.IsDirectory && entry.Device != root.Device)
        {
            Coverage.Record(relativePath, CoverageGapKind.MountBoundary);
            throw Failure(FileSystemErrorCode.LocalStorageError, expectedId, "This path leads to another mounted drive");
        }

        var handle = OpenEntry(parent.Handle, name, entry, expectedId);
        try
        {
            var opened = Linux.Stat(handle);
            if (opened.Inode != entry.Inode || opened.Type != entry.Type)
            {
                throw Failure(FileSystemErrorCode.SharingViolation, expectedId, "This item changed while it was being opened");
            }

            if (!TryIdentity(handle, opened, out var objectId))
            {
                throw Failure(FileSystemErrorCode.LocalStorageError, expectedId, "Couldn't read this item's file identifier");
            }

            if (expectedId != default && expectedId != objectId && !(opened.IsRegularFile && expectedId == LocalIdentity.OfName(parent.Id, name, objectId)))
            {
                throw Failure(FileSystemErrorCode.IdentityMismatch, expectedId, "This item changed since it was checked");
            }

            if (expectDirectory is { } directory && directory != opened.IsDirectory)
            {
                throw Failure(FileSystemErrorCode.MetadataMismatch, expectedId, directory ? "Expected a folder but found a file" : "Expected a file but found a folder");
            }

            var id = expectedId != default ? expectedId : IdentityAt(parent.Id, name, objectId, opened);
            return new Located(handle, ownsHandle: true, parent, ownsParent, relativePath, name, id, objectId, parent.Id, opened, root.Device);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static FileSystemClientException<long> Failure(FileSystemErrorCode code, long objectId, string message, Exception? innerException = null) =>
        new(message, code, objectId, innerException);

    /// <summary>Maps an errno value to the contract's error code for a request that failed with it.</summary>
    internal static FileSystemErrorCode CodeFor(int errno) => errno switch
    {
        Linux.ENOENT => FileSystemErrorCode.PathNotFound,
        Linux.ENOTDIR or Linux.ELOOP => FileSystemErrorCode.DirectoryNotFound,
        Linux.EACCES or Linux.EPERM => FileSystemErrorCode.UnauthorizedAccess,
        Linux.EEXIST or Linux.ENOTEMPTY => FileSystemErrorCode.DuplicateName,
        Linux.ENOSPC or Linux.EDQUOT => FileSystemErrorCode.FreeSpaceExceeded,
        Linux.EBUSY or Linux.ETXTBSY => FileSystemErrorCode.SharingViolation,
        Linux.EROFS => FileSystemErrorCode.ReadOnlyRoot,
        Linux.ENAMETOOLONG or Linux.EINVAL => FileSystemErrorCode.InvalidName,
        Linux.EXDEV or Linux.EIO => FileSystemErrorCode.LocalStorageError,
        _ => FileSystemErrorCode.Unknown,
    };

    /// <summary>
    /// Runs a request so that every failure reaches the engine as a <see cref="FileSystemClientException{TId}"/>, which
    /// is the only exception type its failure handling accepts.
    /// </summary>
    internal static T Guarded<T>(long objectId, Func<T> request)
    {
        try
        {
            return request();
        }
        catch (FileSystemClientException<long>)
        {
            throw;
        }
        catch (LinuxCallException exception)
        {
            throw Failure(CodeFor(exception.Errno), objectId, $"{exception.Call} failed (system error {exception.Errno})", exception);
        }
        catch (IOException exception)
        {
            throw Failure(FileSystemErrorCode.LocalStorageError, objectId, exception.Message, exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw Failure(FileSystemErrorCode.UnauthorizedAccess, objectId, exception.Message, exception);
        }
    }

    internal static bool EntryExists(SafeFileHandle directory, string name)
    {
        try
        {
            Linux.StatEntry(directory, Encoding.UTF8.GetBytes(name));
            return true;
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
        {
            return false;
        }
    }

    internal static string ValidateName(string name) =>
        IsValidName(name) ? name : throw Failure(FileSystemErrorCode.InvalidName, default, "Linux can't use this file or folder name");

    /// <summary>
    /// The longest start of a name that fits in <paramref name="bytes"/> bytes of UTF-8, cut only between whole
    /// characters, so no character is split into bytes that are not UTF-8. A lone surrogate counts as the three bytes of
    /// the replacement character it is encoded as.
    /// </summary>
    internal static string FitName(string name, int bytes)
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

        return name[..length];
    }

    /// <summary>Whether a name is exactly one path component Linux can hold: no separator, dot element or NUL, at most 255 bytes.</summary>
    internal static bool IsValidName(string name) =>
        name.Length > 0 && name is not ("." or "..") && !name.Contains('/', StringComparison.Ordinal) && !name.Contains('\0', StringComparison.Ordinal)
        && Encoding.UTF8.GetByteCount(name) <= MaxNameBytes;

    internal static (string Parent, string Name) Split(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash < 0 ? (string.Empty, relativePath) : (relativePath[..slash], relativePath[(slash + 1)..]);
    }

    /// <summary>Checks that a request path is relative, separated by single slashes and free of dot elements.</summary>
    internal static string RelativePath(string path, long objectId)
    {
        if (path.Length == 0)
        {
            return path;
        }

        if (path.StartsWith('/') || path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal)
            || path.Split('/').Any(part => part is "." or ".."))
        {
            throw Failure(FileSystemErrorCode.InvalidName, objectId, "Enter a path inside the synced folder, without . or ..");
        }

        return path;
    }

    /// <summary>The identity the engine is given for an object at a name: the object's own, unless it is a file with other names as well.</summary>
    internal static long IdentityAt(long directoryId, string name, long objectId, StatxBuffer stat) =>
        stat.IsRegularFile && stat.LinkCount > 1 ? LocalIdentity.OfName(directoryId, name, objectId) : objectId;

    /// <summary>Reads an open object's own identity, which every name of it shares; false where the file system gives none it never reuses.</summary>
    internal static bool TryIdentity(SafeFileHandle handle, StatxBuffer stat, out long identity)
    {
        identity = default;
        if (stat.Inode is 0 or > uint.MaxValue)
        {
            return false;
        }

        try
        {
            identity = LocalIdentity.Compose(stat.Inode, Linux.Generation(handle));
            return true;
        }
        catch (LinuxCallException)
        {
            return false;
        }
    }

    internal Located OpenDirectoryPath(VerifiedRoot root, string path, long objectId)
    {
        SafeFileHandle handle;
        try
        {
            handle = Linux.OpenAt(root.Handle, path.Length == 0 ? "." : path, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow | Linux.OpenNonBlocking, Linux.ResolveConfined);
        }
        catch (LinuxCallException exception) when (exception.Errno is Linux.ENOENT or Linux.ENOTDIR or Linux.ELOOP)
        {
            throw Failure(FileSystemErrorCode.DirectoryNotFound, objectId, "A folder in this path is missing", exception);
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.EXDEV)
        {
            Coverage.Record(path, CoverageGapKind.MountBoundary);
            throw Failure(FileSystemErrorCode.LocalStorageError, objectId, "This path crosses into another mounted drive", exception);
        }

        try
        {
            var stat = Linux.Stat(handle);
            if (!TryIdentity(handle, stat, out var identity))
            {
                throw Failure(FileSystemErrorCode.LocalStorageError, objectId, "Couldn't read this folder's file identifier");
            }

            var (_, name) = Split(path);
            return new Located(handle, ownsHandle: true, parent: null, ownsParent: false, path, name, identity, identity, parentId: default, stat, root.Device);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Whether anything lies at a path beneath the root, a file or a directory, found the way every request finds it but
    /// without reading or hashing anything; a path whose parent is missing holds nothing.
    /// </summary>
    internal bool Holds(string relativePath)
    {
        return Guarded(default, () =>
        {
            using var root = OpenRoot();
            var path = RelativePath(relativePath, default);
            if (path.Length == 0)
            {
                return true;
            }

            var (parentPath, name) = Split(path);
            try
            {
                using var parent = OpenDirectoryPath(root, parentPath, default);
                return EntryExists(parent.Handle, name);
            }
            catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.DirectoryNotFound)
            {
                return false;
            }
        });
    }

    /// <summary>
    /// Every regular file at or beneath a path, with its identity, size and SHA-1, read through the verified root. A path
    /// that does not exist yields nothing; symlinks and special files are skipped.
    /// </summary>
    internal IReadOnlyList<LocalFileState> DescribeFiles(string relativePath)
    {
        return Guarded(default, () =>
        {
            using var root = OpenRoot();
            var path = RelativePath(relativePath, default);
            var files = new List<LocalFileState>();
            if (path.Length == 0)
            {
                Collect(root, Located.ForRoot(root, RootId), files);
                return files;
            }

            var (parentPath, name) = Split(path);
            Located parent;
            try
            {
                parent = OpenDirectoryPath(root, parentPath, default);
            }
            catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.DirectoryNotFound)
            {
                return files;
            }

            using (parent)
            {
                Located target;
                try
                {
                    target = OpenChild(root, parent, parentPath, name, expectedId: default, expectDirectory: null, ownsParent: false);
                }
                catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.PathNotFound)
                {
                    return files;
                }

                using (target)
                {
                    Collect(root, target, files);
                }
            }

            return files;
        });
    }

    /// <summary>
    /// The size of a file, or the total size of the files beneath a directory.
    /// </summary>
    /// <exception cref="FileSystemClientException{TId}">The directory nests deeper than <see cref="RecoveryArea.MaxWalkDepth"/> directories.</exception>
    internal long SizeOf(VerifiedRoot root, Located located) => SizeOf(root, located, depth: 1);

    private long SizeOf(VerifiedRoot root, Located located, int depth)
    {
        if (!located.Stat.IsDirectory)
        {
            return (long)located.Stat.Size;
        }

        RefuseBeyondWalkDepth(located, depth);
        long total = 0;
        foreach (var nameBytes in Linux.ReadDirectory(located.Handle))
        {
            string name;
            try
            {
                name = StrictUtf8.GetString(nameBytes);
            }
            catch (DecoderFallbackException)
            {
                continue;
            }

            // Only the opening is excused: a refusal from deeper in the tree reaches the caller, so no total leaves out
            // the bytes beneath a level the walk would not enter.
            Located child;
            try
            {
                child = OpenChild(root, located, located.RelativePath, name, expectedId: default, expectDirectory: null, ownsParent: false);
            }
            catch (FileSystemClientException<long>)
            {
                // Gone, a symlink or special file, or another file system; none of these is moved as bytes of this tree.
                continue;
            }

            using (child)
            {
                total += SizeOf(root, child, depth + 1);
            }
        }

        return total;
    }

    /// <summary>Adds the regular files at or beneath an object, with their digests, to <paramref name="files"/>.</summary>
    /// <exception cref="FileSystemClientException{TId}">A directory nests deeper than <see cref="RecoveryArea.MaxWalkDepth"/> directories.</exception>
    internal void Collect(VerifiedRoot root, Located located, List<LocalFileState> files) => Collect(root, located, files, depth: 1);

    /// <summary>
    /// Refuses a walk about to enter a directory beyond the deepest any walk descends. Each level a walk enters holds a
    /// descriptor until it returns, and every root shares the service's descriptor limit, so an unbounded walk of a deep
    /// enough tree could leave every other root unable to open anything. A walk that returns a partial answer instead
    /// would let a caller act on files it never saw, so the walk fails whole.
    /// </summary>
    private static void RefuseBeyondWalkDepth(Located directory, int depth)
    {
        if (depth > RecoveryArea.MaxWalkDepth)
        {
            throw Failure(FileSystemErrorCode.LocalStorageError, directory.Id, $"{directory.RelativePath} is nested more than {RecoveryArea.MaxWalkDepth} folders below the starting location. The app can't read this deeply");
        }
    }

    private void Collect(VerifiedRoot root, Located located, List<LocalFileState> files, int depth)
    {
        if (located.Stat.IsRegularFile)
        {
            var nameId = LocalIdentity.OfName(located.ParentId, located.Name, located.ObjectId);
            files.Add(new LocalFileState(located.RelativePath, nameId, located.ObjectId, located.Stat.LinkCount, (long)located.Stat.Size, Sha1.Of(located.Handle)));
            return;
        }

        RefuseBeyondWalkDepth(located, depth);
        foreach (var nameBytes in Linux.ReadDirectory(located.Handle))
        {
            string name;
            try
            {
                name = StrictUtf8.GetString(nameBytes);
            }
            catch (DecoderFallbackException)
            {
                continue;
            }

            if (located.IsRoot && name.Equals(RecoveryArea.FolderName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Located child;
            try
            {
                child = OpenChild(root, located, located.RelativePath, name, expectedId: default, expectDirectory: null, ownsParent: false);
            }
            catch (FileSystemClientException<long> exception) when (exception.ErrorCode is FileSystemErrorCode.PathNotFound or FileSystemErrorCode.LocalStorageError)
            {
                continue;
            }

            using (child)
            {
                Collect(root, child, files, depth + 1);
            }
        }
    }

    internal SafeFileHandle OpenEntry(SafeFileHandle parent, string name, StatxBuffer entry, long expectedId)
    {
        // Reading without updating the access time is only permitted to the owner.
        var flags = Linux.OpenReadOnly | Linux.OpenNoFollow | Linux.OpenNonBlocking
                    | (entry.IsDirectory ? Linux.OpenDirectory : 0)
                    | (entry.UserId == _effectiveUser ? Linux.OpenNoAccessTime : 0);
        try
        {
            return Linux.OpenAt(parent, name, flags, Linux.ResolveConfined);
        }
        catch (LinuxCallException exception) when (exception.Errno is Linux.ENOENT or Linux.ELOOP)
        {
            throw Failure(FileSystemErrorCode.PathNotFound, expectedId, "This item disappeared while it was being opened", exception);
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.EXDEV)
        {
            throw Failure(FileSystemErrorCode.LocalStorageError, expectedId, "This path leads to another mounted drive", exception);
        }
    }
}

/// <summary>What the root path leads to when it is checked.</summary>
public enum RootCheck
{
    /// <summary>The registered storage.</summary>
    Verified,

    /// <summary>Nothing: the root directory or a directory above it does not exist.</summary>
    Missing,

    /// <summary>Something other than the registered storage, such as an empty mountpoint or another drive.</summary>
    Changed,

    /// <summary>The path cannot be read, so its storage cannot be proved.</summary>
    Unreadable,

    /// <summary>
    /// The registered storage, but another mounted file system on a different device presents the same identity, as a
    /// block-level copy does, so the source cannot be told apart.
    /// </summary>
    Ambiguous,

    /// <summary>The registered storage, reached through a different mount than the one work was pinned to.</summary>
    MountChanged,
}

/// <summary>
/// One mount of the root's file system: the device number it is on and the mount identifier the kernel never reuses
/// while the system runs. Unplugging and reconnecting a drive gives a new instance of the same registered storage.
/// </summary>
public readonly record struct MountInstance(ulong Device, ulong MountId);

/// <summary>A root opened and proved to be the registered storage, with the mount it was reached through.</summary>
internal sealed class VerifiedRoot(SafeFileHandle handle, MountInstance mount) : IDisposable
{
    public SafeFileHandle Handle { get; } = handle;

    public MountInstance Mount { get; } = mount;

    /// <summary>The device every covered object must share; a directory on another device is a mount inside the root.</summary>
    public ulong Device => Mount.Device;

    public void Dispose() => Handle.Dispose();
}

/// <summary>
/// Content metadata of a file as it was when a revision began, used to detect a change before commit, with the identity
/// the engine named it by and its own, which it keeps when the commit moves it to another name.
/// </summary>
internal sealed record OriginalFile(
    long Id,
    long ObjectId,
    (ulong Size, long ModifiedSeconds, uint ModifiedNanoseconds, long ChangedSeconds, uint ChangedNanoseconds) Version,
    (ulong Size, long ModifiedSeconds, uint ModifiedNanoseconds) ContentVersion);

/// <summary>An opened object with its parent directory, identity and metadata.</summary>
internal sealed class Located : IDisposable
{
    private SafeFileHandle? _handle;
    private bool _ownsHandle;
    private bool _ownsParent;

    public Located(
        SafeFileHandle handle, bool ownsHandle, Located? parent, bool ownsParent, string relativePath, string name, long id, long objectId, long parentId, StatxBuffer stat, ulong device)
    {
        _handle = handle;
        _ownsHandle = ownsHandle;
        Parent = parent;
        _ownsParent = ownsParent;
        RelativePath = relativePath;
        Name = name;
        Id = id;
        ObjectId = objectId;
        ParentId = parent?.Id ?? parentId;
        Stat = stat;
        Device = device;
    }

    public SafeFileHandle Handle => _handle ?? throw new ObjectDisposedException(nameof(Located));

    public Located? Parent { get; private set; }

    public string RelativePath { get; }

    public string Name { get; }

    /// <summary>Gets the identity the engine knows the object by: the one it was asked for by, or else the one <see cref="ConfinedRoot.IdentityAt"/> gives it at this name.</summary>
    public long Id { get; }

    /// <summary>
    /// Gets the object's own identity, which every name of a file shares and which stays when it moves to another name.
    /// What is known of a file's content is kept under it, and so is any record of a file the client itself moves.
    /// </summary>
    public long ObjectId { get; }

    public long ParentId { get; }

    public StatxBuffer Stat { get; }

    public ulong Device { get; }

    public bool IsRoot => RelativePath.Length == 0;

    public static Located ForRoot(VerifiedRoot root, long rootId) =>
        new(root.Handle, ownsHandle: false, parent: null, ownsParent: false, string.Empty, string.Empty, rootId, rootId, parentId: default, Linux.Stat(root.Handle), root.Device);

    /// <summary>Hands the object's handle to the caller, who becomes responsible for closing it.</summary>
    public SafeFileHandle DetachHandle()
    {
        var handle = Handle;
        _ownsHandle = false;
        return handle;
    }

    /// <summary>Hands the parent directory to the caller, who becomes responsible for disposing it.</summary>
    public Located DetachParent()
    {
        var parent = Parent ?? throw new InvalidOperationException("The root has no parent.");
        if (!_ownsParent)
        {
            throw new InvalidOperationException("The parent belongs to another owner.");
        }

        _ownsParent = false;
        return parent;
    }

    public void Dispose()
    {
        if (_ownsHandle)
        {
            _handle?.Dispose();
        }

        _handle = null;
        if (_ownsParent)
        {
            Parent?.Dispose();
        }
    }
}
