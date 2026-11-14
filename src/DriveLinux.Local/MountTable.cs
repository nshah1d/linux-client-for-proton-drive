using System.Globalization;
using System.Text;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local;

/// <summary>
/// The mounts this process can see, read from <c>/proc/self/mountinfo</c> in the field order of
/// https://man7.org/linux/man-pages/man5/proc_pid_mountinfo.5.html: device as major:minor in the third field, mount
/// point in the fifth, and the file system type after the lone hyphen that ends the optional fields.
/// </summary>
internal static class MountTable
{
    private static readonly string[] ExtTypes = ["ext2", "ext3", "ext4"];

    /// <summary>
    /// Whether a mounted file system of the ext4 family on a device other than <paramref name="device"/> presents
    /// <paramref name="fileSystemId"/>, as a block-level copy mounted beside its original does. Further mounts of the same
    /// device are the same file system and do not count.
    /// </summary>
    /// <remarks>
    /// A mount point that cannot be opened is passed over, because its identifier cannot be read; a copy mounted where this
    /// process cannot reach it is therefore not seen.
    /// </remarks>
    public static bool AnotherDevicePresents(ulong fileSystemId, ulong device)
    {
        foreach (var line in File.ReadLines("/proc/self/mountinfo"))
        {
            var fields = line.Split(' ');
            var separator = Array.IndexOf(fields, "-", 6);
            if (separator < 0 || separator + 1 >= fields.Length || !ExtTypes.Contains(fields[separator + 1], StringComparer.Ordinal))
            {
                continue;
            }

            var numbers = fields[2].Split(':');
            var mounted = ((ulong)uint.Parse(numbers[0], CultureInfo.InvariantCulture) << 32) | uint.Parse(numbers[1], CultureInfo.InvariantCulture);
            if (mounted == device)
            {
                continue;
            }

            SafeFileHandle handle;
            try
            {
                handle = Linux.OpenAt(null, Unescape(fields[4]), Linux.OpenPathOnly | Linux.OpenDirectory, resolve: 0);
            }
            catch (LinuxCallException)
            {
                continue;
            }

            using (handle)
            {
                if (Linux.FileSystem(handle).Id == fileSystemId)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Decodes the three-digit octal escapes that stand for characters such as a space (<c>\040</c>) in a mount point.</summary>
    internal static string Unescape(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
        {
            return field;
        }

        // The format escapes bytes, so the field is walked as bytes: a character outside the Basic Multilingual Plane is two
        // UTF-16 units and would be split if it were walked as characters.
        var raw = Encoding.UTF8.GetBytes(field);
        var bytes = new List<byte>(raw.Length);
        for (var index = 0; index < raw.Length; index++)
        {
            if (raw[index] == (byte)'\\' && IsOctal(raw, index + 1))
            {
                bytes.Add((byte)(((raw[index + 1] - '0') << 6) | ((raw[index + 2] - '0') << 3) | (raw[index + 3] - '0')));
                index += 3;
            }
            else
            {
                bytes.Add(raw[index]);
            }
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }

    private static bool IsOctal(byte[] raw, int start) =>
        start + 3 <= raw.Length && raw.AsSpan(start, 3).IndexOfAnyExceptInRange((byte)'0', (byte)'7') < 0;
}
