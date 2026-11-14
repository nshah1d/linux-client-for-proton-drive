using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local.Native;

/// <summary>
/// The Linux system calls the local client needs, for x86_64. Paths are resolved relative to a directory handle, or are
/// absolute for a root itself, so no request depends on the process's working directory.
/// </summary>
internal static unsafe partial class Linux
{
    public const int OpenReadOnly = 0x0;
    public const int OpenWriteOnly = 0x1;
    public const int OpenReadWrite = 0x2;
    public const int OpenCreate = 0x40;
    public const int OpenExclusive = 0x80;
    public const int OpenNonBlocking = 0x800;
    public const int OpenDirectory = 0x10000;
    public const int OpenNoFollow = 0x20000;
    public const int OpenNoAccessTime = 0x40000;
    public const int OpenCloseOnExec = 0x80000;
    public const int OpenPathOnly = 0x200000;

    public const int AtCurrentDirectory = -100;
    public const int AtSymlinkNoFollow = 0x100;
    public const int AtRemoveDirectory = 0x200;
    public const int AtEmptyPath = 0x1000;

    public const uint RenameNoReplace = 0x1;
    public const uint RenameExchange = 0x2;

    private const int PrGetDumpable = 3;
    private const int PrSetDumpable = 4;

    private const int StackDisabled = 2;
    private const int SignalOnStack = 0x08000000;

    // glibc's struct sigaction on x86_64: the handler, a 128-byte signal mask, then the flags.
    private const int SigactionSize = 152;
    private const int SigactionFlagsOffset = 136;

    public const int ENOENT = 2;
    public const int EIO = 5;
    public const int EAGAIN = 11;
    public const int EACCES = 13;
    public const int EBUSY = 16;
    public const int EEXIST = 17;
    public const int EXDEV = 18;
    public const int ENOTDIR = 20;
    public const int EISDIR = 21;
    public const int EINVAL = 22;
    public const int ENOTTY = 25;
    public const int ETXTBSY = 26;
    public const int ENOSPC = 28;
    public const int EROFS = 30;
    public const int ERANGE = 34;
    public const int ENAMETOOLONG = 36;
    public const int ENOTEMPTY = 39;
    public const int ELOOP = 40;
    public const int ENODATA = 61;
    public const int EOPNOTSUPP = 95;
    public const int EDQUOT = 122;
    public const int EPERM = 1;

    /// <summary>
    /// Resolution confined beneath the starting directory, through no symlink of any kind and across no mount, so a
    /// path text can never lead outside the verified root.
    /// </summary>
    public const ulong ResolveConfined = ResolveNoMountCrossing | ResolveNoMagicLinks | ResolveNoSymlinks | ResolveBeneath;

    /// <summary>Resolution that follows no symbolic or magic link in any component, for a path from the file system's root.</summary>
    public const ulong ResolveNoLinks = ResolveNoMagicLinks | ResolveNoSymlinks;

    public const ushort TypeMask = 0xF000;
    public const ushort TypeDirectory = 0x4000;
    public const ushort TypeRegular = 0x8000;
    public const ushort TypeSymlink = 0xA000;

    private const ulong ResolveNoMountCrossing = 0x01;
    private const ulong ResolveNoMagicLinks = 0x02;
    private const ulong ResolveNoSymlinks = 0x04;
    private const ulong ResolveBeneath = 0x08;

    private const long SysGetdents64 = 217;
    private const long SysOpenat2 = 437;
    private const long SysFaccessat2 = 439;

    private const int SeekSet = 0;

    // FS_IOC_GETVERSION, _IOR('v', 1, long): the inode generation number, which ext4 changes whenever it reuses an
    // inode number.
    private const ulong GetVersionRequest = 0x80087601;

    // fcntl commands, lease types and the signal a lease break is announced with, from asm-generic/fcntl.h and signal.h.
    private const int SetSignal = 10;
    private const int SetLease = 1024;
    private const int GetLease = 1025;
    private const int ReadLock = 0;
    private const int WriteLock = 1;
    private const int Unlock = 2;
    private const int SignalUrgent = 23;

    private const uint StatxBasicStats = 0x7FF;
    private const uint StatxBirthTime = 0x800;
    // STATX_MNT_ID_UNIQUE: a mount identifier the kernel never reuses while the system runs, unlike STATX_MNT_ID's,
    // which a later mount can receive. https://man7.org/linux/man-pages/man2/statx.2.html
    private const uint StatxMountIdUnique = 0x4000;
    // STATX_MNT_ID: the mount identifier the first field of /proc/self/mountinfo lists.
    private const uint StatxMountId = 0x1000;

    // UTIME_OMIT leaves the access time unchanged when only the modification time is set.
    private const long TimeOmit = (1L << 30) - 2;

    /// <summary>POLLIN from poll.h: there is data to read.</summary>
    private const short PollIn = 0x1;

    // SYNC_FILE_RANGE_WAIT_BEFORE | SYNC_FILE_RANGE_WRITE | SYNC_FILE_RANGE_WAIT_AFTER, from linux/fs.h.
    private const uint WriteAndWait = 7;

    /// <summary>Opens <paramref name="path"/> relative to <paramref name="directory"/> with the given resolution limits.</summary>
    public static SafeFileHandle OpenAt(SafeFileHandle? directory, string path, int flags, ulong resolve, uint mode = 0)
    {
        var how = new OpenHow { Flags = (ulong)(flags | OpenCloseOnExec), Mode = mode, Resolve = resolve };
        var directoryFd = directory is null ? AtCurrentDirectory : Descriptor(directory);
        long result;
        fixed (byte* pathBytes = Encode(path))
        {
            result = Openat2(SysOpenat2, directoryFd, pathBytes, &how, (nuint)sizeof(OpenHow));
        }

        ThrowIfFailed(result, "openat2");
        WorkLedger.Count(WorkKind.Opens);
        return new SafeFileHandle(checked((nint)result), ownsHandle: true);
    }

    /// <summary>
    /// Opens a single entry of an open directory by its name as the directory holds it, which need not be valid UTF-8.
    /// </summary>
    public static SafeFileHandle OpenEntry(SafeFileHandle directory, ReadOnlySpan<byte> name, int flags, ulong resolve)
    {
        var how = new OpenHow { Flags = (ulong)(flags | OpenCloseOnExec), Mode = 0, Resolve = resolve };
        long result;
        fixed (byte* nameBytes = Terminated(name))
        {
            result = Openat2(SysOpenat2, Descriptor(directory), nameBytes, &how, (nuint)sizeof(OpenHow));
        }

        ThrowIfFailed(result, "openat2");
        WorkLedger.Count(WorkKind.Opens);
        return new SafeFileHandle(checked((nint)result), ownsHandle: true);
    }

    /// <summary>Reads the metadata of an open handle.</summary>
    public static StatxBuffer Stat(SafeFileHandle handle)
    {
        StatxBuffer buffer;
        fixed (byte* empty = Encode(string.Empty))
        {
            ThrowIfFailed(Statx(Descriptor(handle), empty, AtEmptyPath | AtSymlinkNoFollow, StatxBasicStats | StatxBirthTime | StatxMountIdUnique, &buffer), "statx");
        }

        WorkLedger.Count(WorkKind.Stats);
        return buffer;
    }

    /// <summary>The device of the file system holding what an absolute path names, not following a link at its end, or null when it cannot be read.</summary>
    public static ulong? DeviceAt(string path)
    {
        StatxBuffer buffer;
        fixed (byte* pathBytes = Encode(path))
        {
            if (Statx(AtCurrentDirectory, pathBytes, AtSymlinkNoFollow, StatxBasicStats, &buffer) != 0)
            {
                return null;
            }
        }

        WorkLedger.Count(WorkKind.Stats);
        return buffer.Device;
    }

    /// <summary>Reads the metadata of an entry in a directory without following a symlink.</summary>
    public static StatxBuffer StatEntry(SafeFileHandle directory, ReadOnlySpan<byte> name)
    {
        StatxBuffer buffer;
        fixed (byte* nameBytes = Terminated(name))
        {
            ThrowIfFailed(Statx(Descriptor(directory), nameBytes, AtSymlinkNoFollow, StatxBasicStats | StatxBirthTime | StatxMountIdUnique, &buffer), "statx");
        }

        WorkLedger.Count(WorkKind.Stats);
        return buffer;
    }

    /// <summary>The identifier of the mount an open handle was reached through, as the first field of /proc/self/mountinfo lists it.</summary>
    public static ulong ListedMountId(SafeFileHandle handle)
    {
        StatxBuffer buffer;
        fixed (byte* empty = Encode(string.Empty))
        {
            ThrowIfFailed(Statx(Descriptor(handle), empty, AtEmptyPath | AtSymlinkNoFollow, StatxMountId, &buffer), "statx");
        }

        WorkLedger.Count(WorkKind.Stats);
        return (buffer.Mask & StatxMountId) != 0 ? buffer.MountId : throw new IOException("The system didn't identify the drive holding this open file or folder");
    }

    /// <summary>The path the kernel holds for an open handle, in this process's view of the mounts.</summary>
    public static string HeldPath(SafeFileHandle handle) =>
        new FileInfo($"/proc/self/fd/{Descriptor(handle)}").LinkTarget ?? throw new IOException("The system didn't return a path for this open file or folder");

    /// <summary>Reads the inode generation number of an open file or directory.</summary>
    public static uint Generation(SafeFileHandle handle)
    {
        ulong value = 0;
        ThrowIfFailed(Ioctl(Descriptor(handle), GetVersionRequest, &value), "ioctl(FS_IOC_GETVERSION)");
        return (uint)value;
    }

    /// <summary>
    /// Takes a write lease on an open regular file, which the kernel grants only while no other descriptor in any process
    /// has the file open, and which makes any later open of it wait until the lease is released or broken. The break is
    /// announced with SIGURG because the default announcement, SIGIO, ends the process; nothing here waits for the signal,
    /// since <see cref="HoldsWriteLease"/> reads whether a break is pending.
    /// Leases per F_SETLEASE(2const): https://man7.org/linux/man-pages/man2/F_GETLEASE.2const.html
    /// </summary>
    /// <returns>False when another descriptor has the file open.</returns>
    /// <exception cref="LinuxCallException">The lease cannot be taken for another reason, such as a file this user does not own.</exception>
    public static bool TryWriteLease(SafeFileHandle handle)
    {
        ThrowIfFailed(Fcntl(Descriptor(handle), SetSignal, SignalUrgent), "fcntl(F_SETSIG)");
        if (Fcntl(Descriptor(handle), SetLease, WriteLock) == 0)
        {
            return true;
        }

        var errno = Marshal.GetLastPInvokeError();
        return errno is EAGAIN or EBUSY ? false : throw new LinuxCallException("fcntl(F_SETLEASE)", errno);
    }

    /// <summary>
    /// Takes a read lease on a regular file open for reading, which the kernel grants only while no descriptor in any
    /// process has the file open for writing. A break is announced with SIGURG, as for a write lease.
    /// Leases per F_SETLEASE(2const): https://man7.org/linux/man-pages/man2/F_GETLEASE.2const.html
    /// </summary>
    /// <returns>False when another descriptor has the file open for writing.</returns>
    /// <exception cref="LinuxCallException">The lease cannot be taken for another reason, such as a file this user does not own.</exception>
    public static bool TryReadLease(SafeFileHandle handle)
    {
        ThrowIfFailed(Fcntl(Descriptor(handle), SetSignal, SignalUrgent), "fcntl(F_SETSIG)");
        if (Fcntl(Descriptor(handle), SetLease, ReadLock) == 0)
        {
            return true;
        }

        var errno = Marshal.GetLastPInvokeError();
        return errno is EAGAIN or EBUSY ? false : throw new LinuxCallException("fcntl(F_SETLEASE)", errno);
    }

    /// <summary>Whether a write lease is held on the handle with no break pending, so no other open of the file is waiting.</summary>
    public static bool HoldsWriteLease(SafeFileHandle handle) => Fcntl(Descriptor(handle), GetLease, 0) == WriteLock;

    /// <summary>Releases any lease held on the handle.</summary>
    public static void ReleaseLease(SafeFileHandle handle) => _ = Fcntl(Descriptor(handle), SetLease, Unlock);

    /// <summary>The <c>f_type</c> that ext2, ext3 and ext4 report, from the kernel's <c>EXT4_SUPER_MAGIC</c>.</summary>
    public const long ExtSuperMagic = 0xEF53;

    /// <summary>
    /// Reads the type of the file system holding an open handle, which may be opened for its path only, and its
    /// <c>f_fsid</c>. What <c>f_fsid</c> holds is up to each file system (https://man7.org/linux/man-pages/man2/statfs.2.html);
    /// ext4 sets it to the two 64-bit halves of its superblock UUID combined by exclusive or
    /// (https://github.com/torvalds/linux/blob/9591c3a34f7722bd77f42c98d76fd5a5bad465f0/fs/ext4/super.c#L6171, folded by
    /// https://github.com/torvalds/linux/blob/9591c3a34f7722bd77f42c98d76fd5a5bad465f0/include/linux/statfs.h#L55).
    /// </summary>
    public static (long Type, ulong Id) FileSystem(SafeFileHandle handle)
    {
        StatfsBuffer buffer;
        ThrowIfFailed(Fstatfs(Descriptor(handle), &buffer), "fstatfs");
        return (buffer.Type, ((ulong)(uint)buffer.FileSystemIdHigh << 32) | (uint)buffer.FileSystemIdLow);
    }

    /// <summary>
    /// Reads every entry name in an open directory, excluding the two dot entries. The read starts from the directory's
    /// beginning whatever an earlier read of the same handle left behind: a read continues from the descriptor's offset,
    /// and one handle read twice, as a check before a walk reads it, would otherwise answer empty the second time.
    /// </summary>
    public static List<byte[]> ReadDirectory(SafeFileHandle directory)
    {
        var names = new List<byte[]>();
        var buffer = new byte[64 * 1024];
        ThrowIfFailed(Lseek(Descriptor(directory), 0, SeekSet), "lseek");
        fixed (byte* start = buffer)
        {
            while (true)
            {
                var read = Getdents64(SysGetdents64, Descriptor(directory), start, (nuint)buffer.Length);
                ThrowIfFailed(read, "getdents64");
                if (read == 0)
                {
                    WorkLedger.Count(WorkKind.DirectoryReads);
                    WorkLedger.Count(WorkKind.EntriesListed, names.Count);
                    return names;
                }

                for (var offset = 0; offset < read;)
                {
                    // struct linux_dirent64: d_ino (8), d_off (8), d_reclen (2), d_type (1), then the NUL-terminated name.
                    var recordLength = *(ushort*)(start + offset + 16);
                    var name = new ReadOnlySpan<byte>(start + offset + 19, recordLength - 19);
                    name = name[..name.IndexOf((byte)0)];
                    if (!name.SequenceEqual("."u8) && !name.SequenceEqual(".."u8))
                    {
                        names.Add(name.ToArray());
                    }

                    offset += recordLength;
                }
            }
        }
    }

    /// <summary>Creates a directory inside an open directory.</summary>
    public static void MakeDirectory(SafeFileHandle directory, string name, uint mode)
    {
        fixed (byte* nameBytes = Encode(name))
        {
            ThrowIfFailed(Mkdirat(Descriptor(directory), nameBytes, mode), "mkdirat");
        }
    }

    /// <summary>Renames between two open directories with the given rename flags.</summary>
    public static void Rename(SafeFileHandle fromDirectory, string fromName, SafeFileHandle toDirectory, string toName, uint flags)
    {
        fixed (byte* from = Encode(fromName))
        fixed (byte* to = Encode(toName))
        {
            ThrowIfFailed(Renameat2(Descriptor(fromDirectory), from, Descriptor(toDirectory), to, flags), "renameat2");
        }
    }

    /// <summary>Removes a file, or an empty directory when <paramref name="directory"/> is set.</summary>
    public static void Unlink(SafeFileHandle parent, string name, bool directory)
    {
        fixed (byte* nameBytes = Encode(name))
        {
            ThrowIfFailed(Unlinkat(Descriptor(parent), nameBytes, directory ? AtRemoveDirectory : 0), "unlinkat");
        }
    }

    /// <summary>
    /// Removes an entry of an open directory by its name as the directory holds it, which need not be valid UTF-8: a file
    /// or link, or an empty directory when <paramref name="directory"/> is set.
    /// </summary>
    public static void UnlinkEntry(SafeFileHandle parent, ReadOnlySpan<byte> name, bool directory)
    {
        fixed (byte* nameBytes = Terminated(name))
        {
            ThrowIfFailed(Unlinkat(Descriptor(parent), nameBytes, directory ? AtRemoveDirectory : 0), "unlinkat");
        }
    }

    /// <summary>Sets the modification time of an open file, leaving its access time unchanged.</summary>
    public static void SetModificationTime(SafeFileHandle handle, DateTime utc)
    {
        var ticks = utc.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks;
        var times = stackalloc TimeSpec[2];
        times[0] = new TimeSpec { Seconds = 0, Nanoseconds = TimeOmit };
        times[1] = new TimeSpec { Seconds = ticks / TimeSpan.TicksPerSecond, Nanoseconds = ticks % TimeSpan.TicksPerSecond * 100 };
        ThrowIfFailed(Futimens(Descriptor(handle), times), "futimens");
    }

    /// <summary>Sets whether the process may be dumped, traced or have its memory read by its own user: PR_SET_DUMPABLE.</summary>
    public static void SetDumpable(bool dumpable) => ThrowIfFailed(Prctl(PrSetDumpable, dumpable ? 1u : 0u, 0, 0, 0), "prctl");

    /// <summary>The size of the calling thread's alternate signal stack, or 0 when it has none: sigaltstack.</summary>
    public static long AlternateSignalStackSize()
    {
        SignalStack current;
        ThrowIfFailed(SigAltStack(null, &current), "sigaltstack");
        return (current.Flags & StackDisabled) != 0 ? 0 : (long)current.Size;
    }

    /// <summary>Whether the handler installed for a signal runs on the thread's alternate signal stack: SA_ONSTACK, read with sigaction.</summary>
    public static bool HandledOnAlternateStack(int signal)
    {
        var action = stackalloc byte[SigactionSize];
        ThrowIfFailed(Sigaction(signal, null, action), "sigaction");
        return (*(int*)(action + SigactionFlagsOffset) & SignalOnStack) != 0;
    }

    /// <summary>The first real-time signal as the C library numbers it, which the .NET runtime uses to interrupt a thread.</summary>
    public static int FirstRealTimeSignal() => CurrentSigRtMin();

    /// <summary>Whether the process may be dumped, traced or have its memory read by its own user: PR_GET_DUMPABLE.</summary>
    public static bool IsDumpable()
    {
        var dumpable = Prctl(PrGetDumpable, 0, 0, 0, 0);
        ThrowIfFailed(dumpable, "prctl");
        return dumpable == 1;
    }

    /// <summary>
    /// Whether this process may write in an open directory, as the kernel decides it for the process's own credentials,
    /// mount flags included: false with EROFS or EACCES as the reason, true with none.
    /// </summary>
    public static (bool Writable, int Errno) Writable(SafeFileHandle directory)
    {
        long result;
        fixed (byte* empty = Encode(string.Empty))
        {
            // W_OK, with AT_EMPTY_PATH | AT_EACCESS so the open handle itself is checked against the effective credentials.
            result = Faccessat2(SysFaccessat2, Descriptor(directory), empty, 2, AtEmptyPath | 0x200);
        }

        return result == 0 ? (true, 0) : (false, Marshal.GetLastPInvokeError());
    }

    /// <summary>Flushes a file or directory to storage.</summary>
    public static void Sync(SafeFileHandle handle) => ThrowIfFailed(Fsync(Descriptor(handle)), "fsync");

    /// <summary>
    /// Writes a regular file's dirty pages to storage and waits for them, through any handle on it, one that may only read
    /// included, without touching its times or forcing a journal commit. A page written back is write-protected again in
    /// every process that maps it, so the next write through a mapping stamps the file, which no write to a page still
    /// dirty does. sync_file_range(2): https://man7.org/linux/man-pages/man2/sync_file_range.2.html
    /// </summary>
    public static void WriteBack(SafeFileHandle handle) => ThrowIfFailed(SyncFileRange(Descriptor(handle), 0, 0, WriteAndWait), "sync_file_range");

    /// <summary>
    /// How long after a status change a later write is sure to be stamped differently. Without multigrain timestamps a stamp
    /// comes from a clock that moves once a jiffy, at most 10 ms, so two writes within one jiffy read the same: two jiffies
    /// are enough. An inode too small to hold nanoseconds records whole seconds, which reads as none.
    /// https://docs.kernel.org/filesystems/multigrain-ts.html and https://docs.kernel.org/filesystems/ext4/inodes.html
    /// </summary>
    internal static TimeSpan StampSettlesAfter(uint changedNanoseconds) => TimeSpan.FromMilliseconds(changedNanoseconds == 0 ? 1100 : 20);

    /// <summary>
    /// Waits until a status just read is old enough that any later write is stamped differently from it, so a reading
    /// compared with that status cannot miss a write made after it. A file stamped longer ago than that costs nothing.
    /// </summary>
    public static void WaitPastStamp(StatxBuffer stat)
    {
        var settles = StampSettlesAfter(stat.ChangedNanoseconds);
        var remaining = stat.ChangedUtc + settles - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            // Rounded up, since a sleep ends on a whole millisecond and one cut short would end inside the margin.
            Thread.Sleep((int)Math.Ceiling(Math.Min(remaining.TotalMilliseconds, settles.TotalMilliseconds)));
        }
    }

    /// <summary>The effective user, which decides whether files can be opened without updating their access time.</summary>
    public static uint EffectiveUser() => Geteuid();

    /// <summary>Takes an exclusive advisory lock on an open file without waiting; false when another holder has it.</summary>
    public static bool TryLockExclusive(SafeFileHandle handle)
    {
        const int exclusive = 2;
        const int nonBlocking = 4;
        if (Flock(Descriptor(handle), exclusive | nonBlocking) == 0)
        {
            return true;
        }

        var errno = Marshal.GetLastPInvokeError();
        if (errno == EAGAIN)
        {
            return false;
        }

        throw new LinuxCallException("flock", errno);
    }

    /// <summary>Creates an inotify instance whose descriptor is closed on exec.</summary>
    public static SafeFileHandle InotifyInit()
    {
        // Non-blocking, so the queue is drained at each detection without a reader thread.
        var descriptor = InotifyInit1(OpenCloseOnExec | OpenNonBlocking);
        ThrowIfFailed(descriptor, "inotify_init1");
        return new SafeFileHandle(descriptor, ownsHandle: true);
    }

    /// <summary>
    /// Watches the directory an open handle refers to, through its /proc/self/fd link, so the watch attaches to the
    /// verified directory itself and never to whatever a path text might lead to by then.
    /// </summary>
    public static int InotifyWatch(SafeFileHandle inotify, SafeFileHandle directory, uint mask)
    {
        var path = $"/proc/self/fd/{Descriptor(directory)}";
        int result;
        fixed (byte* pathBytes = Encode(path))
        {
            result = InotifyAddWatch(Descriptor(inotify), pathBytes, mask);
        }

        ThrowIfFailed(result, "inotify_add_watch");
        return result;
    }

    public static void InotifyUnwatch(SafeFileHandle inotify, int watch) => _ = InotifyRmWatch(Descriptor(inotify), watch);

    /// <summary>Reads pending inotify events into <paramref name="buffer"/>, returning 0 when none are waiting.</summary>
    public static int ReadEvents(SafeFileHandle inotify, byte[] buffer)
    {
        long read;
        fixed (byte* start = buffer)
        {
            read = Read(Descriptor(inotify), start, (nuint)buffer.Length);
        }

        if (read < 0 && Marshal.GetLastPInvokeError() == EAGAIN)
        {
            return 0;
        }

        ThrowIfFailed(read, "read(inotify)");
        return (int)read;
    }

    /// <summary>
    /// Whether a descriptor has input waiting, asked without waiting and without reading, so whatever is queued stays
    /// queued for its reader.
    /// </summary>
    public static bool Readable(SafeFileHandle handle)
    {
        var request = new PollRequest { Descriptor = Descriptor(handle), Events = PollIn };
        var ready = Poll(&request, 1, timeout: 0);
        ThrowIfFailed(ready, "poll");
        return ready > 0 && (request.Returned & PollIn) != 0;
    }

    /// <summary>Sets the permission bits of the file an open handle refers to.</summary>
    public static void ChangeMode(SafeFileHandle handle, uint mode) => ThrowIfFailed(Fchmod(Descriptor(handle), mode), "fchmod");

    /// <summary>
    /// The value of an extended attribute of the object a handle refers to, or null when it has none or its file system
    /// holds no such attributes. It is read through the handle's /proc/self/fd link, so a path-only handle can be read.
    /// </summary>
    public static byte[]? GetAttribute(SafeFileHandle handle, string name)
    {
        var path = Encode($"/proc/self/fd/{Descriptor(handle)}");
        var attribute = Encode(name);
        fixed (byte* pathBytes = path)
        fixed (byte* nameBytes = attribute)
        {
            while (true)
            {
                var size = GetXattr(pathBytes, nameBytes, null, 0);
                if (size < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno is ENODATA or EOPNOTSUPP)
                    {
                        return null;
                    }

                    throw new LinuxCallException("getxattr", errno);
                }

                var value = new byte[size];
                fixed (byte* valueBytes = value)
                {
                    var read = GetXattr(pathBytes, nameBytes, valueBytes, (nuint)value.Length);
                    if (read >= 0)
                    {
                        return value[..(int)read];
                    }

                    // The attribute grew between the two calls; ask for its size again.
                    if (Marshal.GetLastPInvokeError() != ERANGE)
                    {
                        throw new LinuxCallException("getxattr", Marshal.GetLastPInvokeError());
                    }
                }
            }
        }
    }

    /// <summary>Sets an extended attribute of the object a handle refers to, through its /proc/self/fd link.</summary>
    public static void SetAttribute(SafeFileHandle handle, string name, byte[] value)
    {
        var path = Encode($"/proc/self/fd/{Descriptor(handle)}");
        var attribute = Encode(name);
        fixed (byte* pathBytes = path)
        fixed (byte* nameBytes = attribute)
        fixed (byte* valueBytes = value)
        {
            ThrowIfFailed(SetXattr(pathBytes, nameBytes, valueBytes, (nuint)value.Length, 0), "setxattr");
        }
    }

    /// <summary>
    /// Removes an extended attribute of the object a handle refers to, through its /proc/self/fd link. An attribute the
    /// object does not have, or that its file system cannot hold, is already absent and is not an error.
    /// </summary>
    public static void RemoveAttribute(SafeFileHandle handle, string name)
    {
        var path = Encode($"/proc/self/fd/{Descriptor(handle)}");
        var attribute = Encode(name);
        fixed (byte* pathBytes = path)
        fixed (byte* nameBytes = attribute)
        {
            if (RemoveXattr(pathBytes, nameBytes) < 0 && Marshal.GetLastPInvokeError() is var errno and not (ENODATA or EOPNOTSUPP))
            {
                throw new LinuxCallException("removexattr", errno);
            }
        }
    }

    /// <summary>The process's file mode creation mask, read from /proc/self/status without changing it.</summary>
    public static uint ProcessUmask()
    {
        var line = File.ReadLines("/proc/self/status").FirstOrDefault(entry => entry.StartsWith("Umask:", StringComparison.Ordinal))
            ?? throw new LinuxCallException("umask", EINVAL);
        return Convert.ToUInt32(line["Umask:".Length..].Trim(), 8);
    }

    /// <summary>Encodes a .NET path as NUL-terminated UTF-8.</summary>
    public static byte[] Encode(string value)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(value) + 1];
        Encoding.UTF8.GetBytes(value, bytes);
        return bytes;
    }

    private static byte[] Terminated(ReadOnlySpan<byte> name)
    {
        var bytes = new byte[name.Length + 1];
        name.CopyTo(bytes);
        return bytes;
    }

    private static int Descriptor(SafeFileHandle handle) => (int)handle.DangerousGetHandle();

    private static void ThrowIfFailed(long result, string call)
    {
        if (result < 0)
        {
            throw new LinuxCallException(call, Marshal.GetLastPInvokeError());
        }
    }

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long Openat2(long number, int directory, byte* path, OpenHow* how, nuint size);

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long Getdents64(long number, int directory, byte* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "lseek", SetLastError = true)]
    private static partial long Lseek(int descriptor, long offset, int whence);

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static partial int Statx(int directory, byte* path, int flags, uint mask, StatxBuffer* buffer);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(int descriptor, ulong request, ulong* value);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int descriptor, int command, int argument);

    [LibraryImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static partial int Fstatfs(int descriptor, StatfsBuffer* buffer);

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long Faccessat2(long number, int directory, byte* path, int mode, int flags);

    [LibraryImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static partial int Prctl(int option, nuint argument2, nuint argument3, nuint argument4, nuint argument5);

    [LibraryImport("libc", EntryPoint = "sigaltstack", SetLastError = true)]
    private static partial int SigAltStack(SignalStack* stack, SignalStack* previous);

    [LibraryImport("libc", EntryPoint = "sigaction", SetLastError = true)]
    private static partial int Sigaction(int signal, byte* action, byte* previous);

    [LibraryImport("libc", EntryPoint = "__libc_current_sigrtmin")]
    private static partial int CurrentSigRtMin();

    [LibraryImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static partial int Mkdirat(int directory, byte* name, uint mode);

    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static partial int Renameat2(int fromDirectory, byte* from, int toDirectory, byte* to, uint flags);

    [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static partial int Unlinkat(int directory, byte* name, int flags);

    [LibraryImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static partial int Fchmod(int descriptor, uint mode);

    [LibraryImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static partial nint GetXattr(byte* path, byte* name, byte* value, nuint size);

    [LibraryImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static partial int SetXattr(byte* path, byte* name, byte* value, nuint size, int flags);

    [LibraryImport("libc", EntryPoint = "removexattr", SetLastError = true)]
    private static partial int RemoveXattr(byte* path, byte* name);

    [LibraryImport("libc", EntryPoint = "futimens", SetLastError = true)]
    private static partial int Futimens(int descriptor, TimeSpec* times);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int descriptor);

    [LibraryImport("libc", EntryPoint = "sync_file_range", SetLastError = true)]
    private static partial int SyncFileRange(int descriptor, long offset, long count, uint flags);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(int descriptor, int operation);

    [LibraryImport("libc", EntryPoint = "inotify_init1", SetLastError = true)]
    private static partial int InotifyInit1(int flags);

    [LibraryImport("libc", EntryPoint = "inotify_add_watch", SetLastError = true)]
    private static partial int InotifyAddWatch(int descriptor, byte* path, uint mask);

    [LibraryImport("libc", EntryPoint = "inotify_rm_watch", SetLastError = true)]
    private static partial int InotifyRmWatch(int descriptor, int watch);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint Read(int descriptor, byte* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(PollRequest* requests, nuint count, int timeout);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint Geteuid();

    /// <summary>struct pollfd from poll.h.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PollRequest
    {
        public int Descriptor;
        public short Events;
        public short Returned;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    /// <summary>stack_t: an alternate signal stack's base, flags and size.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SignalStack
    {
        public nint Base;
        public int Flags;
        public nuint Size;
    }

    // struct statfs on x86_64: seven longs, the two-int file system identifier, then four more longs and spare space.
    [StructLayout(LayoutKind.Explicit, Size = 120)]
    private struct StatfsBuffer
    {
        [FieldOffset(0)]
        public long Type;

        [FieldOffset(56)]
        public int FileSystemIdLow;

        [FieldOffset(60)]
        public int FileSystemIdHigh;
    }
}

/// <summary>The fields of struct statx the local client reads, at their kernel ABI offsets.</summary>
[StructLayout(LayoutKind.Explicit, Size = 256)]
internal struct StatxBuffer
{
    [FieldOffset(0)]
    public uint Mask;

    [FieldOffset(16)]
    public uint LinkCount;

    [FieldOffset(20)]
    public uint UserId;

    [FieldOffset(28)]
    public ushort Mode;

    [FieldOffset(32)]
    public ulong Inode;

    [FieldOffset(40)]
    public ulong Size;

    [FieldOffset(80)]
    public long BornSeconds;

    [FieldOffset(88)]
    public uint BornNanoseconds;

    [FieldOffset(96)]
    public long ChangedSeconds;

    [FieldOffset(104)]
    public uint ChangedNanoseconds;

    [FieldOffset(112)]
    public long ModifiedSeconds;

    [FieldOffset(120)]
    public uint ModifiedNanoseconds;

    [FieldOffset(136)]
    public uint DeviceMajor;

    [FieldOffset(140)]
    public uint DeviceMinor;

    /// <summary>The unique identifier of the mount the object was reached through; see <see cref="HasUniqueMountId"/>.</summary>
    [FieldOffset(144)]
    public ulong MountId;

    /// <summary>Whether the kernel filled <see cref="MountId"/> with the never-reused identifier it was asked for.</summary>
    public readonly bool HasUniqueMountId => (Mask & 0x4000) != 0;

    /// <summary>Whether the file system recorded the object's birth time, STATX_BTIME in statx(2).</summary>
    public readonly bool HasBirthTime => (Mask & 0x800) != 0;

    public readonly ushort Type => (ushort)(Mode & Linux.TypeMask);

    public readonly bool IsDirectory => Type == Linux.TypeDirectory;

    public readonly bool IsRegularFile => Type == Linux.TypeRegular;

    public readonly ulong Device => ((ulong)DeviceMajor << 32) | DeviceMinor;

    public readonly DateTime ModifiedUtc => ToUtc(ModifiedSeconds, ModifiedNanoseconds);

    public readonly DateTime ChangedUtc => ToUtc(ChangedSeconds, ChangedNanoseconds);

    /// <summary>The creation time where the file system records one, otherwise the modification time.</summary>
    public readonly DateTime CreatedUtc => (Mask & 0x800) != 0 ? ToUtc(BornSeconds, BornNanoseconds) : ModifiedUtc;

    /// <summary>
    /// The size, modification time and status change time together, which differ after a truncation, a metadata change or
    /// a write stamped later than the last stamp. A change within the stamp clock's tick of the last, or a write to a mapped
    /// page still dirty, moves nothing, so a reading waits past the stamp and writes the file back before it is compared.
    /// </summary>
    public readonly (ulong Size, long ModifiedSeconds, uint ModifiedNanoseconds, long ChangedSeconds, uint ChangedNanoseconds) Version =>
        (Size, ModifiedSeconds, ModifiedNanoseconds, ChangedSeconds, ChangedNanoseconds);

    /// <summary>
    /// The size and modification time, which a write changes. Unlike <see cref="Version"/> it survives a rename, which
    /// updates the status change time.
    /// </summary>
    public readonly (ulong Size, long ModifiedSeconds, uint ModifiedNanoseconds) ContentVersion =>
        (Size, ModifiedSeconds, ModifiedNanoseconds);

    private static DateTime ToUtc(long seconds, uint nanoseconds) =>
        DateTime.UnixEpoch.AddTicks((seconds * TimeSpan.TicksPerSecond) + (nanoseconds / 100));
}

/// <summary>A failed system call with its errno value.</summary>
internal sealed class LinuxCallException(string call, int errno)
    : IOException($"{call} failed (system error {errno})")
{
    public string Call { get; } = call;

    public int Errno { get; } = errno;
}
