using DriveLinux.Sync;

namespace DriveLinux.Service.Remote;

/// <summary>
/// The root's Trash operations over the SDK binding. Proton lists the trashed objects of the whole volume, each the
/// object that was moved to Trash and never its contents; only those whose parents lead to the root are the root's, and
/// each is reported with the path it had there.
/// </summary>
internal sealed class RemoteTrash(IDriveNodes drive, string rootUid) : IRemoteTrash
{
    /// <summary>The deepest ancestry walked to place an object beneath the root.</summary>
    private const int MaxDepth = 512;

    public async Task<IReadOnlyList<TrashedObject>> ListAsync(CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        await foreach (var id in drive.TrashedAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(id);
        }

        var listed = new List<TrashedObject>();
        if (ids.Count == 0)
        {
            return listed;
        }

        // The batched read returns whatever Proton answers, so only an object that was asked for and still reads as trashed
        // is listed: the purge plan, its ticket and the permanent deletion are all made from this listing.
        var asked = ids.ToHashSet(StringComparer.Ordinal);
        var trashed = new List<DriveNode>();
        await foreach (var node in drive.GetManyAsync(ids, cancellationToken).ConfigureAwait(false))
        {
            if (asked.Remove(node.Uid) && node.IsTrashed && node.ParentUid is not null)
            {
                trashed.Add(node);
            }
        }

        var ancestors = await AncestorsAsync(trashed, cancellationToken).ConfigureAwait(false);
        foreach (var node in trashed)
        {
            var (inside, path) = await PathAsync(node, ancestors, cancellationToken).ConfigureAwait(false);
            if (!inside)
            {
                continue;
            }

            listed.Add(new TrashedObject(
                node.Uid,
                node.ParentUid!,
                node.Name,
                path,
                node.IsFolder,
                node.IsFolder ? 0 : node.Revision?.ClaimedSize ?? -1,
                node.Revision is { Sha1Verified: true, ClaimedSha1: { } sha1 } ? Convert.ToHexStringLower(sha1.Span) : null,
                node.TrashTime?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        }

        return [.. listed.OrderBy(trashed => trashed.Path ?? string.Empty, StringComparer.Ordinal).ThenBy(trashed => trashed.Id, StringComparer.Ordinal)];
    }

    public Task RestoreAsync(string nodeId, CancellationToken cancellationToken) => drive.RestoreAsync(nodeId, cancellationToken);

    public Task DeleteForGoodAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken) => drive.DeleteForGoodAsync(nodeIds, cancellationToken);

    /// <summary>
    /// The folders above the trashed objects, read a level at a time with one batched read for each level, so placing the
    /// objects costs a read for each level of depth rather than one for each folder. Only what a level asked for counts,
    /// since the plan a permanent deletion is made from follows these parents: a folder the batch leaves out, or answers
    /// twice in contradiction, is not recorded, and the walk reads it alone.
    /// </summary>
    private async Task<Dictionary<string, DriveNode?>> AncestorsAsync(IReadOnlyList<DriveNode> trashed, CancellationToken cancellationToken)
    {
        var ancestors = new Dictionary<string, DriveNode?>(StringComparer.Ordinal);
        var level = ParentsToRead(trashed, ancestors);
        for (var depth = 0; depth < MaxDepth && level.Count > 0; depth++)
        {
            var answered = new Dictionary<string, DriveNode>(StringComparer.Ordinal);
            var contradicted = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var folder in drive.GetManyAsync(level, cancellationToken).ConfigureAwait(false))
            {
                if (level.Contains(folder.Uid) && !answered.TryAdd(folder.Uid, folder) && answered[folder.Uid] != folder)
                {
                    contradicted.Add(folder.Uid);
                }
            }

            var found = answered.Values.Where(folder => !contradicted.Contains(folder.Uid) && ancestors.TryAdd(folder.Uid, folder)).ToList();
            level = ParentsToRead(found, ancestors);
        }

        return ancestors;
    }

    private HashSet<string> ParentsToRead(IEnumerable<DriveNode> nodes, Dictionary<string, DriveNode?> ancestors) =>
        nodes.Select(node => node.ParentUid).OfType<string>().Where(uid => uid != rootUid && !ancestors.ContainsKey(uid)).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether the object's parents lead to the root, and its path from the root when every name on the way decrypts.</summary>
    private async Task<(bool Inside, string? Path)> PathAsync(DriveNode node, Dictionary<string, DriveNode?> ancestors, CancellationToken cancellationToken)
    {
        var names = new List<string?> { node.Name };
        var seen = new HashSet<string>(StringComparer.Ordinal) { node.Uid };
        var current = node;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (current.ParentUid is not { } parentUid || !seen.Add(parentUid))
            {
                return (false, null);
            }

            if (parentUid == rootUid)
            {
                names.Reverse();
                return (true, names.Contains(null) ? null : string.Join('/', names));
            }

            if (!ancestors.TryGetValue(parentUid, out var parent))
            {
                parent = await drive.GetAsync(parentUid, cancellationToken).ConfigureAwait(false);
                ancestors[parentUid] = parent;
            }

            if (parent is null || !parent.IsFolder || parent.Uid != parentUid)
            {
                return (false, null);
            }

            names.Add(parent.Name);
            current = parent;
        }

        return (false, null);
    }
}
