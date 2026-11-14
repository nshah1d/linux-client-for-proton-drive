namespace DriveLinux.Sync;

/// <summary>An object of a root in Proton's Trash, as Proton lists it: the trashed object itself, never the contents of a trashed folder.</summary>
/// <param name="Id">The object's node identity.</param>
/// <param name="ParentId">The folder it was trashed from, where a restore returns it.</param>
/// <param name="Name">Its decrypted name, or null when it cannot be decrypted.</param>
/// <param name="Path">Its path from the root as it stood when trashed, or null when a name on the way cannot be decrypted.</param>
/// <param name="IsDirectory">Whether the object is a folder.</param>
/// <param name="Size">A file's size as its uploader claimed it, -1 where it claimed none, and 0 for a folder.</param>
/// <param name="Sha1">A file's SHA-1 in hexadecimal as Proton holds it verified, or null.</param>
/// <param name="TrashedAt">When it was moved to Trash, or null when that is not known; a folder restored and trashed again reads differently.</param>
public sealed record TrashedObject(string Id, string ParentId, string? Name, string? Path, bool IsDirectory, long Size, string? Sha1, string? TrashedAt = null);

/// <summary>
/// The Trash operations the recovery actions need beyond the engine's contract, confined to the objects whose parents
/// lead to the root. Nothing in synchronisation calls them; each is reached only through an admitted operation.
/// </summary>
public interface IRemoteTrash
{
    /// <summary>The objects in Proton's Trash whose parents lead to the root.</summary>
    Task<IReadOnlyList<TrashedObject>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Restores one object from Trash to the folder it was trashed from.</summary>
    Task RestoreAsync(string nodeId, CancellationToken cancellationToken);

    /// <summary>Deletes objects in Trash for good. Only the purge operation calls it, under a ticket naming exactly these objects.</summary>
    Task DeleteForGoodAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken);
}
