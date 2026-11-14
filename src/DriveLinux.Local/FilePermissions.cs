using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;

namespace DriveLinux.Local;

/// <summary>
/// The permissions a downloaded file is published with. Its content is written into a temporary file created
/// owner-only, so no plaintext is ever readable by more than the owner while it is written; the permissions it ends
/// with are set on that file before it takes its place.
/// </summary>
/// <remarks>
/// <para>
/// A revision of an existing file takes that file's permission bits, without set-user-ID, set-group-ID or sticky, and
/// its POSIX access ACL when it has one, or no access ACL when it has none, even where the directory's default ACL
/// gave one to the temporary file, so replacing a private file never makes it more readable.
/// </para>
/// <para>
/// A new file takes what an ordinary program creating it would get, masked by the process's umask, but never write for
/// its group or for others, whatever the umask: decrypted content written to a file others may change would be uploaded
/// as the account's own on the next pass. In a directory with a default ACL it takes the ACL the kernel would give it,
/// since that ACL is the directory owner's own statement of who may write there. That inheritance is not recomputed
/// here: an empty template is created beside it with the ordinary mode, its mode and ACL as the kernel set them are
/// copied, and the template is removed. Its hidden name begins with <c>.~</c>, which neither the watcher nor the engine
/// synchronises, so a template a crash leaves behind is never uploaded. The service runs with an owner-only umask, so
/// the files it creates are owner-only unless a directory's default ACL says otherwise.
/// </para>
/// <para>
/// A new folder follows the same rule: what an ordinary program asks for, masked by the umask, but never write for its
/// group or others, since anyone who could write in it could add files that would be uploaded as the account's own;
/// in a parent with a default ACL the kernel applies that ACL, as it does for a file.
/// </para>
/// </remarks>
internal static class FilePermissions
{
    /// <summary>Owner read and write, the mode every temporary file is created with.</summary>
    public const uint OwnerOnly = 0x180;

    private const string AccessAcl = "system.posix_acl_access";
    private const string DefaultAcl = "system.posix_acl_default";

    /// <summary>Read and write for owner, group and others, the mode an ordinary program asks for when it creates a file.</summary>
    private const uint OrdinaryNewFile = 0x1B6;

    /// <summary>The permission bits a published file may carry: read, write and execute for each class, nothing more.</summary>
    private const uint PermissionBits = 0x1FF;

    /// <summary>Write for the group and for others, which a new file or folder never takes from the umask alone.</summary>
    private const uint SharedWrite = 0x12;

    /// <summary>Read, write and search for owner, group and others, the mode an ordinary program asks for when it creates a folder.</summary>
    private const uint OrdinaryNewFolder = 0x1FF;

    /// <summary>The mode to create a new folder with in <paramref name="parent"/>: the ordinary one without shared write, unless the parent has a default ACL.</summary>
    public static uint ForNewFolder(SafeFileHandle parent) =>
        Linux.GetAttribute(parent, DefaultAcl) is null ? OrdinaryNewFolder & ~SharedWrite : OrdinaryNewFolder;

    /// <summary>
    /// Gives a replacement the permission bits and access ACL of the file it replaces. The kernel gives a file created
    /// in a directory with a default ACL that ACL's entries, so a replacement of a file without an access ACL loses its
    /// own before its mode is set; with the entries kept, setting the mode would open the ACL's mask to every named user
    /// and group in it.
    /// </summary>
    public static void CopyFrom(SafeFileHandle original, SafeFileHandle replacement)
    {
        var acl = Linux.GetAttribute(original, AccessAcl);
        if (acl is null)
        {
            Linux.RemoveAttribute(replacement, AccessAcl);
        }

        Linux.ChangeMode(replacement, Linux.Stat(original).Mode & PermissionBits);
        if (acl is not null)
        {
            Linux.SetAttribute(replacement, AccessAcl, acl);
        }
    }

    /// <summary>Gives a new file the permissions an ordinary program creating it in this directory would get.</summary>
    public static void ForNewFile(SafeFileHandle directory, SafeFileHandle file)
    {
        if (Linux.GetAttribute(directory, DefaultAcl) is null)
        {
            Linux.ChangeMode(file, OrdinaryNewFile & ~Linux.ProcessUmask() & ~SharedWrite & PermissionBits);
            return;
        }

        var templateName = $".~permissions-{Guid.NewGuid():N}";
        using var template = Linux.OpenAt(
            directory,
            templateName,
            Linux.OpenWriteOnly | Linux.OpenCreate | Linux.OpenExclusive | Linux.OpenNoFollow | Linux.OpenCloseOnExec,
            Linux.ResolveConfined,
            OrdinaryNewFile);
        try
        {
            Linux.ChangeMode(file, Linux.Stat(template).Mode & PermissionBits);
            if (Linux.GetAttribute(template, AccessAcl) is { } acl)
            {
                Linux.SetAttribute(file, AccessAcl, acl);
            }
        }
        finally
        {
            Linux.Unlink(directory, templateName, directory: false);
        }
    }
}
