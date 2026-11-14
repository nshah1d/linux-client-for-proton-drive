using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local;

/// <summary>
/// The exclusive hold one service instance keeps on its state directory, so a second instance over the same state
/// refuses to start rather than planning against the same roots.
/// </summary>
/// <remarks>
/// The hold is an advisory lock on a file in the directory, released by the kernel when the process ends however it
/// ends, so a crashed instance never leaves the directory locked. The lock file is opened refusing a link anywhere in its
/// path, so a state directory reached through a link is refused before anything is read from it. Another process of the
/// same user can still hold the lock and so keep the service from starting; it could equally stop the service, so the
/// hold guards against a second instance, not against that user.
/// <para>
/// The state path itself is checked first, without following it: a link would put the journal, the session and the
/// engine's stores wherever it points, and a file in its place or a directory of another user's is no state of this
/// user's. Each is refused with <see cref="StateDirectoryRefusedException"/>, which names it, rather than an error from
/// whichever call first meets it.
/// </para>
/// </remarks>
public sealed class StateDirectoryLock : IDisposable
{
    public const string FileName = "service.lock";

    private readonly SafeFileHandle _handle;

    private StateDirectoryLock(SafeFileHandle handle)
    {
        _handle = handle;
    }

    /// <summary>Takes the hold, or returns null when another instance holds it.</summary>
    /// <exception cref="StateDirectoryRefusedException">The state path or its lock file is a link or lies beneath one, is not what it should be, cannot be made or opened for want of permission, or another user owns it.</exception>
    public static StateDirectoryLock? TryAcquire(string stateDirectory)
    {
        RefuseUnusable(stateDirectory);
        SafeFileHandle handle;
        try
        {
            Directory.CreateDirectory(stateDirectory);

            // Opened directly rather than through the runtime's file API, whose own sharing emulation takes a lock at open
            // and would fail the open instead of letting the hold report another holder.
            handle = Linux.OpenAt(null, Path.Combine(stateDirectory, FileName), Linux.OpenReadWrite | Linux.OpenCreate | Linux.OpenNoFollow, Linux.ResolveNoLinks, mode: 0x180);
        }
        catch (LinuxCallException exception) when (StaysUnusable(exception.Errno))
        {
            throw new StateDirectoryRefusedException($"Couldn't open {FileName} in {stateDirectory} (system error {exception.Errno}). It must be a separate file reached without symbolic links");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or (IOException and not LinuxCallException) && !PassesByItself(exception))
        {
            throw new StateDirectoryRefusedException($"Couldn't create the app's saved-data folder at {stateDirectory}: {exception.Message}");
        }

        try
        {
            if (Linux.TryLockExclusive(handle))
            {
                return new StateDirectoryLock(handle);
            }
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        handle.Dispose();
        return null;
    }

    public void Dispose() => _handle.Dispose();

    /// <summary>Whether a failure making the state directory passes by itself, as a full disk or a spent quota does, so the exit is one the unit restarts on. The runtime carries the system's error number in the exception's result.</summary>
    internal static bool PassesByItself(Exception exception) => exception is IOException { HResult: Linux.ENOSPC or Linux.EDQUOT };

    /// <summary>Whether a failure opening the state path is one that stays until someone repairs it, unlike running out of descriptors.</summary>
    private static bool StaysUnusable(int errno) => errno is Linux.ELOOP or Linux.ENOTDIR or Linux.EISDIR or Linux.EACCES or Linux.EPERM or Linux.EROFS;

    /// <summary>Refuses a state path that exists as anything but a directory of this user's; one that does not exist yet passes.</summary>
    private static void RefuseUnusable(string stateDirectory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory));
        if (Path.GetDirectoryName(full) is not { } parentPath)
        {
            throw new StateDirectoryRefusedException($"{full} is the top of the file system. Choose a separate folder for the app's saved data");
        }

        StatxBuffer entry;
        try
        {
            using var parent = Linux.OpenAt(null, parentPath, Linux.OpenReadOnly | Linux.OpenDirectory, Linux.ResolveNoLinks);
            entry = Linux.StatEntry(parent, System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(full)));
        }
        catch (LinuxCallException exception) when (exception.Errno == Linux.ENOENT)
        {
            return;
        }
        catch (LinuxCallException exception) when (StaysUnusable(exception.Errno))
        {
            throw new StateDirectoryRefusedException($"Couldn't reach {full} without a symbolic link or an unreadable folder (system error {exception.Errno}). The app's saved-data path must contain no symbolic links");
        }

        if (entry.Type == Linux.TypeSymlink)
        {
            throw new StateDirectoryRefusedException($"{full} is a symbolic link. The app's saved data needs a separate folder reached without symbolic links");
        }

        if (!entry.IsDirectory)
        {
            throw new StateDirectoryRefusedException($"{full} isn't a folder. Something else is in the app's saved-data location");
        }

        if (entry.UserId != Linux.EffectiveUser())
        {
            throw new StateDirectoryRefusedException($"{full} belongs to user {entry.UserId}. It must belong to the service's user, {Linux.EffectiveUser()}");
        }
    }
}

/// <summary>The state path cannot hold this service's state; the message names the path and why.</summary>
public sealed class StateDirectoryRefusedException(string message) : Exception(message);
