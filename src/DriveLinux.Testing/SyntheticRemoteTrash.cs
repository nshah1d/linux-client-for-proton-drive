using DriveLinux.Sync;

namespace DriveLinux.Testing;

/// <summary>
/// A synthetic replica's Trash, behaving as Proton's does: it lists the trashed objects themselves and never their
/// contents, restores an object to the folder it came from only while that folder is live and the name is free, and
/// deletes only trashed objects for good. Every permanent deletion is recorded so a test can show none happened.
/// </summary>
/// <param name="tree">The replica's tree, whose trashed nodes this Trash lists, restores and deletes.</param>
/// <param name="restored">Called with each restored node, so the scenario can publish the event the service would.</param>
public sealed class SyntheticRemoteTrash(SyntheticTree<string> tree, Action<SyntheticNode<string>>? restored = null) : IRemoteTrash
{
    /// <summary>Gets the identities deleted for good, in order.</summary>
    public List<string> Purged { get; } = [];

    public Task<IReadOnlyList<TrashedObject>> ListAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TrashedObject>>([.. tree.TrashedRoots()
            .Where(node => node.Parent is not null)
            .Select(node => new TrashedObject(
                node.Id,
                node.Parent!.Id,
                node.Name,
                node.RelativePath(tree.Root),
                node.IsDirectory,
                node.IsDirectory ? 0 : node.Content.LongLength,
                node.IsDirectory ? null : Convert.ToHexStringLower(Sha1.Of(node.Content)),
                node.Trashing.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .OrderBy(trashed => trashed.Path, StringComparer.Ordinal)]);

    public Task RestoreAsync(string nodeId, CancellationToken cancellationToken)
    {
        var node = tree.TrashedRoots().SingleOrDefault(candidate => candidate.Id == nodeId)
            ?? throw new InvalidOperationException("The object is not in Trash");
        var parent = node.Parent is { } candidate && (candidate == tree.Root || tree.Find(candidate.Id) is not null)
            ? candidate
            : throw new InvalidOperationException("The folder it came from is not live");
        if (parent.Children.Any(child => child.Name == node.Name))
        {
            throw new InvalidOperationException("The name is taken in the folder it came from");
        }

        tree.Restore(node, parent);
        restored?.Invoke(node);
        return Task.CompletedTask;
    }

    public Task DeleteForGoodAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        foreach (var id in nodeIds)
        {
            var node = tree.TrashedRoots().SingleOrDefault(candidate => candidate.Id == id)
                ?? throw new InvalidOperationException("Only an object in Trash is deleted for good");
            tree.Purge(node);
            Purged.Add(id);
        }

        return Task.CompletedTask;
    }
}
