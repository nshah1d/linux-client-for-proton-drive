namespace DriveLinux.Service;

/// <summary>
/// Keeps everything in the client's own state directory readable and writable by its owner alone: files owner read and
/// write at most, directories owner read, write and search at most.
/// </summary>
/// <remarks>
/// The service creates its state under an owner-only umask, but a store made by a process without one, such as a
/// command run before that umask was set, keeps the mode it was created with. The directory's own mode keeps others out,
/// and tightening every entry at each start keeps them out as well, so no future change to that one directory exposes a
/// journal, a cache or an engine database. A link is never followed and never changed, and only the group and other bits
/// are taken away, so an owner bit is never added.
/// </remarks>
public static class StateDirectoryModes
{
    private const UnixFileMode GroupAndOthers =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>Takes every group and other permission from the state directory and everything beneath it, and returns how many entries changed.</summary>
    public static int Tighten(string stateDirectory)
    {
        var changed = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (var path in Directory.EnumerateFileSystemEntries(stateDirectory, "*", options).Prepend(stateDirectory))
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & GroupAndOthers) != 0)
            {
                File.SetUnixFileMode(path, mode & ~GroupAndOthers);
                changed++;
            }
        }

        return changed;
    }
}
