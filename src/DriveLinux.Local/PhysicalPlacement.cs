using System.Globalization;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local;

/// <summary>
/// Where a directory lies on its storage, whichever path reaches it: the device of the file system holding it and its
/// path from that file system's own root. A bind mount presents a directory, or a folder inside one, at a second path
/// that shares nothing with the first, so paths compared as text see two separate trees where there is one; compared by
/// placement, the two are the same directory or one holds the other.
/// </summary>
/// <remarks>
/// The path from the file system's root is the root of the mount the directory was reached through, as the fourth field
/// of <c>/proc/self/mountinfo</c> gives it (https://man7.org/linux/man-pages/man5/proc_pid_mountinfo.5.html), joined
/// with the rest of the path the kernel holds for the open directory below that mount's point. The device separates a
/// second view of one file system, which every bind mount of it shares, from a block-level copy, which presents the same
/// identifier and paths but is other storage.
/// </remarks>
public sealed record PhysicalPlacement(ulong Device, string Within)
{
    private const string MountInfo = "/proc/self/mountinfo";

    /// <summary>The placement of the directory at <paramref name="path"/>, or null when no directory is there.</summary>
    /// <param name="path">The directory's path.</param>
    /// <param name="followLinks">
    /// Whether symlinks on the way are followed, as for a directory the service was given, rather than refused, as for a
    /// root, whose path may hold none.
    /// </param>
    /// <exception cref="IOException">The directory exists but where it lies could not be read.</exception>
    public static PhysicalPlacement? Of(string path, bool followLinks = false)
    {
        SafeFileHandle handle;
        try
        {
            handle = Linux.OpenAt(null, path, Linux.OpenPathOnly | Linux.OpenDirectory, followLinks ? 0 : LocalRootBinding.RootPathResolution);
        }
        catch (LinuxCallException exception) when (exception.Errno is Linux.ENOENT or Linux.ENOTDIR or Linux.ELOOP)
        {
            return null;
        }

        using (handle)
        {
            return Of(handle);
        }
    }

    /// <summary>The placement of an open directory, or null when it has been removed.</summary>
    /// <exception cref="IOException">Where the directory lies could not be read.</exception>
    public static PhysicalPlacement? Of(SafeFileHandle directory)
    {
        var stat = Linux.Stat(directory);
        if (stat.LinkCount == 0)
        {
            return null;
        }

        var held = Linux.HeldPath(directory);
        var mount = Linux.ListedMountId(directory).ToString(CultureInfo.InvariantCulture);
        foreach (var line in File.ReadLines(MountInfo))
        {
            var fields = line.Split(' ');
            if (fields.Length < 5 || fields[0] != mount)
            {
                continue;
            }

            var root = MountTable.Unescape(fields[3]);
            var point = MountTable.Unescape(fields[4]);
            if (!Holds(point, held))
            {
                throw new IOException($"The folder at {held} isn't inside the drive mounted at {point}");
            }

            var below = point == "/" ? held : held[point.Length..];
            var within = root == "/" ? below : root + below;
            return new PhysicalPlacement(stat.Device, within.Length == 0 ? "/" : within);
        }

        throw new IOException($"The drive holding the folder at {held} wasn't listed in {MountInfo}");
    }

    /// <summary>Whether this placement is <paramref name="other"/>'s or holds it.</summary>
    public bool Holds(PhysicalPlacement other) => Device == other.Device && Holds(Within, other.Within);

    /// <summary>Whether either placement is the other's or holds it.</summary>
    public bool Overlaps(PhysicalPlacement other) => Holds(other) || other.Holds(this);

    /// <summary>Compares paths element by element, so /data does not hold /database.</summary>
    private static bool Holds(string outer, string inner) =>
        inner == outer || inner.StartsWith(outer.EndsWith('/') ? outer : outer + "/", StringComparison.Ordinal);
}
