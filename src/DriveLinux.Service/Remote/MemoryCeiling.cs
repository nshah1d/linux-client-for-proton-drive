using System.Globalization;

namespace DriveLinux.Service.Remote;

/// <summary>The memory the kernel will let this process's control group use, read from the unified hierarchy.</summary>
internal static class MemoryCeiling
{
    /// <summary>
    /// The smallest throttle or limit set on the process's control group or any above it, since each of them binds it, or
    /// null when none is set or the hierarchy cannot be read. The throttle counts as the ceiling: above it the service is
    /// slowed, which is not a size to run at.
    /// </summary>
    /// <param name="membership">The file naming the process's control group, the kernel's own unless a test gives another.</param>
    /// <param name="hierarchy">Where the unified hierarchy is mounted.</param>
    public static long? Read(string membership = "/proc/self/cgroup", string hierarchy = "/sys/fs/cgroup")
    {
        string? group;
        try
        {
            group = File.ReadLines(membership).FirstOrDefault(line => line.StartsWith("0::", StringComparison.Ordinal))?[3..].Trim('/');
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (group is null)
        {
            return null;
        }

        long? smallest = null;
        while (true)
        {
            foreach (var setting in new[] { "memory.high", "memory.max" })
            {
                if (Limit(Path.Combine(hierarchy, group, setting)) is { } limit)
                {
                    smallest = Math.Min(smallest ?? limit, limit);
                }
            }

            if (group.Length == 0)
            {
                return smallest;
            }

            group = group.LastIndexOf('/') is var cut and >= 0 ? group[..cut] : string.Empty;
        }
    }

    /// <summary>
    /// Half of the machine's memory, the throttle the unit sets, for a process on which the unified hierarchy shows no
    /// limit, so a root is still measured against what the machine can spare. Null when the figure cannot be read.
    /// </summary>
    /// <param name="memoryInfo">The file naming the machine's memory, the kernel's own unless a test gives another.</param>
    public static long? HalfOfTheMachine(string memoryInfo = "/proc/meminfo")
    {
        try
        {
            return File.ReadLines(memoryInfo).FirstOrDefault(line => line.StartsWith("MemTotal:", StringComparison.Ordinal))?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var kibibytes, "kB"]
                && long.TryParse(kibibytes, NumberStyles.None, CultureInfo.InvariantCulture, out var total) ? total * 1024 / 2 : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A setting's bytes, or null when it is absent, unreadable, or the kernel's word for no limit.</summary>
    private static long? Limit(string path)
    {
        try
        {
            return long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
