using System.IO.Enumeration;
using DriveLinux.Local.Native;

namespace DriveLinux.Local;

/// <summary>Counts a tree as far as a root's watcher and engine would hold it.</summary>
public static class TreeCount
{
    /// <summary>
    /// The files and directories beneath a folder, the folder itself counted as a directory, read by name without
    /// following a link, and counted no further than one past either limit, so a count over a vast tree ends as soon as
    /// the answer is known. A recovery area at the top is left out, because what it keeps is never synchronised or watched.
    /// Nothing is counted past a directory on another file system, which the local client and the watcher both stop at,
    /// so a mount inside a root costs the root nothing.
    /// </summary>
    /// <exception cref="OperationCanceledException">The count was given up before it finished.</exception>
    public static (long Files, long Directories) Of(string path, long? fileLimit, long? directoryLimit, CancellationToken cancellationToken = default)
    {
        long files = 0;
        long directories = 1;
        var device = Linux.DeviceAt(path);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var entries = new FileSystemEnumerable<bool>(path, (ref FileSystemEntry entry) => entry.IsDirectory, options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !IsRecoveryArea(ref entry),
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsRecoveryArea(ref entry) && Linux.DeviceAt(entry.ToSpecifiedFullPath()) == device,
        };
        foreach (var isDirectory in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (isDirectory)
            {
                directories++;
            }
            else
            {
                files++;
            }

            if (files > fileLimit || directories > directoryLimit)
            {
                break;
            }
        }

        return (files, directories);

        static bool IsRecoveryArea(ref FileSystemEntry entry) =>
            entry.Directory.SequenceEqual(entry.RootDirectory) && entry.FileName.Equals(RecoveryArea.FolderName, StringComparison.OrdinalIgnoreCase);
    }
}
