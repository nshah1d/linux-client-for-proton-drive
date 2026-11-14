using System.Text;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local;

/// <summary>
/// A file written beside its destination under a hidden temporary name and published into place by one rename, so the
/// destination name never holds partial content. Every local writer publishes through it: a download, a restore or an
/// export, and the service's own durable files.
/// </summary>
/// <remarks>
/// <para>
/// The temporary file is created beneath the directory's open handle, exclusively and without following a link or
/// leaving the directory, with the mode the caller gives, owner-only unless it asks otherwise, so its content is never
/// readable more widely than that while it is written. The permissions it is published with are set on its open
/// handle, so they never land on another file through a descriptor number the kernel has given out again.
/// </para>
/// <para>
/// Publication is one rename within the directory: one that never replaces anything, an exchange with the file being
/// replaced, or an atomic replacement. Until it is published or discarded, disposing removes the temporary file, and
/// only while its name still holds the file this publication created, so a name someone else has reused since, or a
/// replaced file an exchange left under the temporary name, is never removed.
/// </para>
/// </remarks>
internal sealed class Publication : IDisposable
{
    private readonly SafeFileHandle _directory;
    private readonly StatxBuffer _created;
    private SafeFileHandle? _file;
    private bool _settled;

    private Publication(SafeFileHandle directory, string temporaryName, SafeFileHandle file, StatxBuffer created)
    {
        _directory = directory;
        _file = file;
        _created = created;
        TemporaryName = temporaryName;
    }

    /// <summary>Gets the hidden name the file is written under until it is published.</summary>
    public string TemporaryName { get; }

    /// <summary>Gets the open temporary file, which the publication owns.</summary>
    /// <exception cref="InvalidOperationException">The file has been closed.</exception>
    public SafeFileHandle File => _file ?? throw new InvalidOperationException("The temporary file has been closed");

    /// <summary>
    /// Creates the temporary file in <paramref name="directory"/>, which the publication writes beneath but does not
    /// own, so the caller keeps the directory open until the publication is disposed.
    /// </summary>
    /// <exception cref="LinuxCallException">The name is taken, with EEXIST, or the file cannot be created.</exception>
    public static Publication Begin(SafeFileHandle directory, string temporaryName, uint mode = FilePermissions.OwnerOnly)
    {
        var file = Linux.OpenAt(
            directory,
            temporaryName,
            Linux.OpenReadWrite | Linux.OpenCreate | Linux.OpenExclusive | Linux.OpenNoFollow,
            Linux.ResolveConfined,
            mode);
        try
        {
            return new Publication(directory, temporaryName, file, Linux.Stat(file));
        }
        catch
        {
            file.Dispose();
            TryUnlink(directory, temporaryName);
            throw;
        }
    }

    /// <summary>Flushes the written content to storage.</summary>
    public void Flush() => Linux.Sync(File);

    /// <summary>Gives the file the permissions an ordinary program creating it in this directory would get.</summary>
    public void PermitAsNewFile() => FilePermissions.ForNewFile(_directory, File);

    /// <summary>Gives the file the permission bits and access ACL of the file it is about to replace.</summary>
    public void PermitAs(SafeFileHandle replaced) => FilePermissions.CopyFrom(replaced, File);

    /// <summary>
    /// Closes the temporary file before it is published. A file closed after a rename reports its close under the new
    /// name, which a watcher would take for a write there; closed first, it reports under the hidden name.
    /// </summary>
    public void Close()
    {
        _file?.Dispose();
        _file = null;
    }

    /// <summary>Publishes the file under <paramref name="name"/>, refusing when anything already has that name.</summary>
    /// <exception cref="LinuxCallException">The name is taken, with EEXIST, or the rename fails.</exception>
    public void PublishNew(string name)
    {
        Linux.Rename(_directory, TemporaryName, _directory, name, Linux.RenameNoReplace);
        _settled = true;
    }

    /// <summary>
    /// Exchanges the file with the one at <paramref name="name"/> in one step. The replaced file then sits under the
    /// temporary name, where the caller keeps or removes it; disposing never touches it.
    /// </summary>
    /// <exception cref="LinuxCallException">Nothing is at the name, with ENOENT, or the exchange fails.</exception>
    public void PublishExchange(string name)
    {
        Linux.Rename(_directory, TemporaryName, _directory, name, Linux.RenameExchange);
        _settled = true;
    }

    /// <summary>Publishes the file under <paramref name="name"/>, atomically replacing whatever had that name.</summary>
    /// <exception cref="LinuxCallException">The rename fails.</exception>
    public void PublishReplacing(string name)
    {
        Linux.Rename(_directory, TemporaryName, _directory, name, 0);
        _settled = true;
    }

    /// <summary>Removes the unpublished temporary file now, when its name still holds the file this publication created.</summary>
    /// <exception cref="LinuxCallException">The name cannot be read or the file cannot be removed.</exception>
    public void Discard()
    {
        var named = Linux.StatEntry(_directory, Encoding.UTF8.GetBytes(TemporaryName));
        if (named.Inode == _created.Inode && named.Device == _created.Device)
        {
            Linux.Unlink(_directory, TemporaryName, directory: false);
        }

        _settled = true;
    }

    /// <summary>Flushes the directory, so a rename in it survives a power loss.</summary>
    public void FlushDirectory() => Linux.Sync(_directory);

    public void Dispose()
    {
        Close();
        if (!_settled)
        {
            RemoveIfCreatedHere();
            _settled = true;
        }
    }

    /// <summary>Removes the temporary name only if it still holds the file this publication created.</summary>
    private void RemoveIfCreatedHere()
    {
        try
        {
            var named = Linux.StatEntry(_directory, Encoding.UTF8.GetBytes(TemporaryName));
            if (named.Inode == _created.Inode && named.Device == _created.Device)
            {
                Linux.Unlink(_directory, TemporaryName, directory: false);
            }
        }
        catch (LinuxCallException)
        {
            // Already gone, or the directory is unreachable; a leftover hidden name is ignored by the engine and the watcher.
        }
    }

    private static void TryUnlink(SafeFileHandle directory, string name)
    {
        try
        {
            Linux.Unlink(directory, name, directory: false);
        }
        catch (LinuxCallException)
        {
            // Left under its hidden name, which the engine and the watcher ignore.
        }
    }
}
