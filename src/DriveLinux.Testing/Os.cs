using System.Runtime.InteropServices;
using System.Text;

namespace DriveLinux.Testing;

/// <summary>
/// System calls the tests use to build awkward trees. Mounting needs the tests to run inside a user and mount
/// namespace, which the build provides; outside one, the mount tests fail rather than pass without testing anything.
/// </summary>
public static partial class Os
{
    public static void MountTmpfs(string target, string options = "size=4m")
    {
        if (Mount("tmpfs", target, "tmpfs", 0, options) != 0)
        {
            throw new InvalidOperationException($"mounting tmpfs failed with errno {Marshal.GetLastPInvokeError()}; the tests need a user and mount namespace");
        }
    }

    public static void Unmount(string target)
    {
        if (Umount2(target, 0) != 0)
        {
            throw new InvalidOperationException($"unmounting failed with errno {Marshal.GetLastPInvokeError()}");
        }
    }

    /// <summary>Mounts the directory tree at <paramref name="source"/> again at <paramref name="target"/>, a new mount of the same file system.</summary>
    public static void BindMount(string source, string target)
    {
        // MS_BIND
        if (Mount(source, target, string.Empty, 0x1000, string.Empty) != 0)
        {
            throw new InvalidOperationException($"bind mounting failed with errno {Marshal.GetLastPInvokeError()}; the tests need a user and mount namespace");
        }
    }

    /// <summary>Mounts the directory tree at <paramref name="source"/> again at <paramref name="target"/>, read-only.</summary>
    public static void BindMountReadOnly(string source, string target)
    {
        BindMount(source, target);

        // MS_REMOUNT | MS_BIND | MS_RDONLY
        if (Mount(string.Empty, target, string.Empty, 0x20 | 0x1000 | 0x1, string.Empty) != 0)
        {
            throw new InvalidOperationException($"remounting read-only failed with errno {Marshal.GetLastPInvokeError()}");
        }
    }

    /// <summary>
    /// Detaches a mount from the namespace at once while handles already open on it keep working, as a drive pulled out
    /// under an open file appears to the process holding it until its next path lookup.
    /// </summary>
    public static void DetachMount(string target)
    {
        // MNT_DETACH
        if (Umount2(target, 2) != 0)
        {
            throw new InvalidOperationException($"detaching the mount failed with errno {Marshal.GetLastPInvokeError()}");
        }
    }

    public static void HardLink(string existing, string newPath)
    {
        if (Link(existing, newPath) != 0)
        {
            throw new InvalidOperationException($"link failed with errno {Marshal.GetLastPInvokeError()}");
        }
    }

    /// <summary>Sets a file's modification time to the nanosecond, which the runtime's own call rounds to a hundred, and leaves its access time.</summary>
    public static void SetModificationTime(string path, long seconds, long nanoseconds)
    {
        const int CurrentDirectory = -100;
        const long Omit = (1L << 30) - 2;
        if (Utimensat(CurrentDirectory, path, [0, Omit, seconds, nanoseconds], 0) != 0)
        {
            throw new InvalidOperationException($"utimensat failed with errno {Marshal.GetLastPInvokeError()}");
        }
    }

    public static void Fifo(string path)
    {
        if (Mkfifo(path, 0x1A4) != 0)
        {
            throw new InvalidOperationException($"mkfifo failed with errno {Marshal.GetLastPInvokeError()}");
        }
    }

    /// <summary>Whether the path names a regular file, without following a symlink; reading a pipe would block.</summary>
    public static bool IsRegularFile(string path)
    {
        var buffer = new byte[256];
        if (Statx(-100, path, 0x100, 0x1, buffer) != 0)
        {
            throw new InvalidOperationException($"statx failed with errno {Marshal.GetLastPInvokeError()}");
        }

        // stx_mode is the 16-bit field at offset 28 of struct statx.
        return (BitConverter.ToUInt16(buffer, 28) & 0xF000) == 0x8000;
    }

    /// <summary>Creates an empty file whose name is the given bytes, which need not be valid UTF-8.</summary>
    public static void FileWithRawName(string directory, byte[] name)
    {
        byte[] path = [.. Encoding.UTF8.GetBytes(directory + "/"), .. name, 0];
        var descriptor = Creat(path, 0x1A4);
        if (descriptor < 0)
        {
            throw new InvalidOperationException($"creat failed with errno {Marshal.GetLastPInvokeError()}");
        }

        _ = Close(descriptor);
    }

    /// <summary>
    /// Lowers the process's limit on open descriptors to <paramref name="descriptors"/> until the returned value is
    /// disposed, when the earlier limit returns. The limit is the whole process's, so a test using it runs alone.
    /// </summary>
    public static IDisposable LowerDescriptorLimit(ulong descriptors)
    {
        var before = new ulong[2];
        if (GetRlimit(DescriptorLimit, before) != 0 || SetRlimit(DescriptorLimit, [descriptors, before[1]]) != 0)
        {
            throw new InvalidOperationException($"the descriptor limit could not be lowered: errno {Marshal.GetLastPInvokeError()}");
        }

        return new Restore(() => SetRlimit(DescriptorLimit, before));
    }

    /// <summary>
    /// Sets the process's umask to <paramref name="mask"/> until the returned value is disposed, when the earlier one
    /// returns. The umask is the whole process's, so a test using it runs alone.
    /// </summary>
    public static IDisposable Umask(uint mask)
    {
        var before = SetUmask(mask);
        return new Restore(() => _ = SetUmask(before));
    }

    /// <summary>RLIMIT_NOFILE.</summary>
    private const int DescriptorLimit = 7;

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    [LibraryImport("libc", EntryPoint = "umask")]
    private static partial uint SetUmask(uint mask);

    [LibraryImport("libc", EntryPoint = "getrlimit", SetLastError = true)]
    private static partial int GetRlimit(int resource, ulong[] limit);

    [LibraryImport("libc", EntryPoint = "setrlimit", SetLastError = true)]
    private static partial int SetRlimit(int resource, ulong[] limit);

    [LibraryImport("libc", EntryPoint = "mount", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Mount(string source, string target, string type, ulong flags, string data);

    [LibraryImport("libc", EntryPoint = "umount2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Umount2(string target, int flags);

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string existing, string newPath);

    [LibraryImport("libc", EntryPoint = "utimensat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Utimensat(int directory, string path, long[] times, int flags);

    [LibraryImport("libc", EntryPoint = "mkfifo", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Mkfifo(string path, uint mode);

    [LibraryImport("libc", EntryPoint = "creat", SetLastError = true)]
    private static partial int Creat(byte[] path, uint mode);

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int directory, string path, int flags, uint mask, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);
}
