using DriveLinux.Service.Control;
using DriveLinux.Service.Sessions;

namespace DriveLinux.Service.Remote;

/// <summary>One node of the remote Drive as the folder commands see it.</summary>
/// <param name="Uid">The node's full identity, as the SDK writes it.</param>
/// <param name="Name">The decrypted name, or null when it cannot be decrypted.</param>
/// <param name="IsFolder">Whether the node is a folder.</param>
/// <param name="IsTrashed">Whether the node is in Trash.</param>
/// <param name="AuthorshipVerified">Whether both the name and the key signatures verify against a named author.</param>
public sealed record RemoteEntry(string Uid, string? Name, bool IsFolder, bool IsTrashed, bool AuthorshipVerified);

/// <summary>
/// The part of the remote Drive the folder commands use: My files, a folder's children, folder creation and the folders
/// other accounts share with this one.
/// </summary>
public interface IRemoteDrive : IAsyncDisposable
{
    Task<RemoteEntry> MyFilesAsync(CancellationToken cancellationToken);

    /// <summary>The nodes other accounts share with this one, as Proton lists them; none unless a binding provides them.</summary>
    IAsyncEnumerable<RemoteEntry> SharedWithMeAsync(CancellationToken cancellationToken) => AsyncEnumerable.Empty<RemoteEntry>();

    IAsyncEnumerable<RemoteEntry> ChildrenAsync(string folderUid, CancellationToken cancellationToken);

    /// <exception cref="RemoteNameTakenException">An object with that name already exists in the parent.</exception>
    Task<RemoteEntry> CreateFolderAsync(string parentUid, string name, CancellationToken cancellationToken);
}

/// <summary>A share as the app may offer it: its name, whether adding it as a root would be accepted, and why not.</summary>
public sealed record SharedFolder(string? Name, bool Usable, string? Reason);

/// <summary>The remote refused a folder because its parent already holds an object with that name.</summary>
public sealed class RemoteNameTakenException : Exception
{
    public RemoteNameTakenException()
    {
    }

    public RemoteNameTakenException(string message)
        : base(message)
    {
    }

    public RemoteNameTakenException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Finds the remote folder a root is registered against, and creates the folders its path still needs, without ever
/// adopting a folder this account cannot prove: a file holding a name, a folder in Trash, a folder whose name or key
/// signature does not verify, a name held by more than one object, and a folder answered as its own parent are each
/// refused rather than used.
/// </summary>
public static class RemoteFolder
{
    /// <summary>
    /// Finds a folder another account shares with this one, by name among the shares this account holds, and never
    /// creates anything: the folder used is exactly one live folder of that name whose name and key signatures verify,
    /// so a file of the name, a folder in Trash, an unverified folder and a name held by more than one share are each
    /// refused. A share no longer listed is not an error; it is reported absent.
    /// </summary>
    internal static async Task<(RemoteEntry? Folder, int? Exit)> FindSharedAsync(IRemoteDrive drive, string name, ITerminal terminal, CancellationToken cancellationToken)
    {
        if (name.Length == 0 || name is "." or ".." || name.Contains('/', StringComparison.Ordinal))
        {
            terminal.WriteLine("The folder name must be one non-empty path segment.");
            return (null, Protocol.ExitCode(ResultClass.Refused));
        }

        RemoteEntry? match = null;
        await foreach (var shared in drive.SharedWithMeAsync(cancellationToken).ConfigureAwait(false))
        {
            if (shared.Name != name)
            {
                continue;
            }

            if (!shared.IsFolder)
            {
                terminal.WriteLine($"A file named {name} is shared with this account. Only folders can sync.");
                return (null, Protocol.ExitCode(ResultClass.Refused));
            }

            if (match is not null)
            {
                terminal.WriteLine($"Several shared folders are named {name}. None of them can sync until only one has that name.");
                return (null, Protocol.ExitCode(ResultClass.Refused));
            }

            match = shared;
        }

        if (match is { IsTrashed: true })
        {
            terminal.WriteLine($"The shared folder {name} is in Trash. It won't be used.");
            return (null, Protocol.ExitCode(ResultClass.Refused));
        }

        if (match is { AuthorshipVerified: false })
        {
            terminal.WriteLine($"Couldn't verify the shared folder {name}'s name or encryption key. It won't be used.");
            return (null, Protocol.ExitCode(ResultClass.Refused));
        }

        return (match, null);
    }

    /// <summary>
    /// Every share by name, each marked usable only where <see cref="FindSharedAsync"/> would accept it: one live folder
    /// of that name whose name and key signatures verify, with no file of the name shared beside it.
    /// </summary>
    internal static IReadOnlyList<SharedFolder> Shares(IEnumerable<RemoteEntry> shared) =>
        [.. shared
            .GroupBy(entry => entry.Name, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Key is null
                ? new SharedFolder(null, false, "Couldn't decrypt the name")
                : group.Any(entry => !entry.IsFolder)
                    ? new SharedFolder(group.Key, false, "This name belongs to a shared file. Only folders can sync")
                    : group.Count() > 1
                        ? new SharedFolder(group.Key, false, "Several shared folders have this name. None of them can sync until only one has that name")
                        : group.Single().IsTrashed
                            ? new SharedFolder(group.Key, false, "This folder is in Trash")
                            : !group.Single().AuthorshipVerified
                                ? new SharedFolder(group.Key, false, "Couldn't verify this folder's name or encryption key")
                                : new SharedFolder(group.Key, true, null))];

    /// <summary>
    /// Where a path from My files leads, without changing anything: the one live folder it names; or, where the path
    /// runs past the folders that exist, the deepest live folder it reaches and the names beneath it still to be
    /// created; or why it is refused. A name held by a file, by more than one object, by a folder in Trash or by a folder
    /// whose name or key signature does not verify is refused rather than adopted or created beside, so a root never
    /// lands in a folder this account cannot prove, and an empty segment, `.` or `..` is refused before anything is read.
    /// </summary>
    internal static async Task<RemotePathLookup> LookUpAsync(IRemoteDrive folders, string path, CancellationToken cancellationToken)
    {
        var segments = path.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
        {
            return RemotePathLookup.Refused("Enter a folder path from My files. Use folder names separated by /, without empty names, . or ..");
        }

        var current = await folders.MyFilesAsync(cancellationToken).ConfigureAwait(false);
        for (var index = 0; index < segments.Length; index++)
        {
            var named = new List<RemoteEntry>();
            await foreach (var child in folders.ChildrenAsync(current.Uid, cancellationToken).ConfigureAwait(false))
            {
                if (child.Name == segments[index])
                {
                    named.Add(child);
                }
            }

            var where = string.Join('/', segments[..(index + 1)]);
            switch (named)
            {
                case []:
                    return new RemotePathLookup(null, current.Uid, segments[index..], null);
                case [{ IsFolder: false }]:
                    return RemotePathLookup.Refused($"{where} in My files is a file. Choose a folder");
                case [{ IsTrashed: true }]:
                    return RemotePathLookup.Refused($"{where} in My files is in Trash. Restore it or permanently delete it in Proton Drive on the web first");
                case [{ AuthorshipVerified: false }]:
                    return RemotePathLookup.Refused($"Couldn't verify the name or encryption key of {where} in My files. This folder won't be used");
                case [var only] when only.Uid == current.Uid:
                    return RemotePathLookup.Refused($"Proton Drive returned {where} as its own parent folder. This folder won't be used");
                case [var only]:
                    current = only;
                    break;
                default:
                    return RemotePathLookup.Refused($"More than one item is named {where} in My files. Rename or remove the duplicates before syncing");
            }
        }

        return new RemotePathLookup(current, null, [], null);
    }

    /// <summary>
    /// Creates the folders <paramref name="names"/>, each inside the one before, beneath <paramref name="under"/>, and
    /// returns the last one's identity. Each is looked for first and a live, verified folder of the name is used as it
    /// is, so a commit retried after Proton created a folder whose answer was lost uses it rather than creating another;
    /// anything else holding the name stops the walk.
    /// </summary>
    /// <exception cref="InvalidOperationException">A name is held by something other than one usable folder, or the remote answered with an identity already in the path.</exception>
    internal static async Task<string> CreatePathAsync(IRemoteDrive folders, string under, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var current = under;
        foreach (var name in names)
        {
            var existing = await UsableChildAsync(folders, current, name, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                try
                {
                    existing = (await folders.CreateFolderAsync(current, name, cancellationToken).ConfigureAwait(false)).Uid;
                }
                catch (RemoteNameTakenException)
                {
                    existing = await UsableChildAsync(folders, current, name, cancellationToken).ConfigureAwait(false)
                        ?? throw new InvalidOperationException($"The name {name} is taken in Proton Drive, but no usable folder with that name could be found");
                }
            }

            if (existing == current || existing == under)
            {
                throw new InvalidOperationException($"Proton Drive returned the new folder {name} as a folder above it. This folder won't be used");
            }

            current = existing;
        }

        return current;
    }

    /// <summary>The one live, verified folder named <paramref name="name"/> in a folder; null when nothing holds the name.</summary>
    /// <exception cref="InvalidOperationException">The name is held by a file, by more than one object, or by a folder in Trash or not verified.</exception>
    private static async Task<string?> UsableChildAsync(IRemoteDrive folders, string parent, string name, CancellationToken cancellationToken)
    {
        var named = new List<RemoteEntry>();
        await foreach (var child in folders.ChildrenAsync(parent, cancellationToken).ConfigureAwait(false))
        {
            if (child.Name == name)
            {
                named.Add(child);
            }
        }

        return named switch
        {
            [] => null,
            [{ IsFolder: true, IsTrashed: false, AuthorshipVerified: true } only] => only.Uid,
            _ => throw new InvalidOperationException($"The name {name} is taken by an item that can't be used for sync. No folder was created with the same name"),
        };
    }
}

/// <summary>
/// A path from My files as <see cref="RemoteFolder.LookUpAsync"/> finds it: the live folder it names, or the deepest
/// live folder it reaches and the names still to be created beneath it, or the reason it is refused.
/// </summary>
public sealed record RemotePathLookup(RemoteEntry? Folder, string? Under, IReadOnlyList<string> Missing, string? Refusal)
{
    public static RemotePathLookup Refused(string reason) => new(null, null, [], reason);
}
