namespace DriveLinux.Service.Remote;

/// <summary>
/// Reads of Proton's nodes that never take a node a batched answer left out for one Proton does not hold, and never take
/// an answer about one node for an answer about another.
/// </summary>
internal static class DriveNodeReads
{
    /// <summary>
    /// How many omitted identities are read at once. Emptying a large Trash reports thousands of nodes gone in one batch, and
    /// each of them then costs a request of its own.
    /// </summary>
    private const int OmittedReadsAtOnce = 4;

    /// <summary>
    /// The nodes Proton holds among these identities: read in one batched request, then, for every identity the batch left
    /// out, read alone, since a batched answer can leave out a node that exists. An identity that is absent after both
    /// reads is one Proton says it does not hold.
    /// </summary>
    /// <exception cref="InvalidDataException">A read of one node was answered with another.</exception>
    public static async Task<Dictionary<string, DriveNode>> ReadManyAsync(this IDriveNodes drive, IReadOnlyCollection<string> uids, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, DriveNode>(StringComparer.Ordinal);
        await foreach (var node in drive.GetManyAsync(uids, cancellationToken).ConfigureAwait(false))
        {
            found[node.Uid] = node;
        }

        var omitted = uids.Distinct(StringComparer.Ordinal).Where(uid => !found.ContainsKey(uid)).ToList();
        var read = new DriveNode?[omitted.Count];
        await Parallel.ForAsync(0, omitted.Count, new ParallelOptions { MaxDegreeOfParallelism = OmittedReadsAtOnce, CancellationToken = cancellationToken }, async (index, token) =>
            read[index] = await drive.ReadOneAsync(omitted[index], token).ConfigureAwait(false)).ConfigureAwait(false);
        foreach (var node in read)
        {
            if (node is not null)
            {
                found[node.Uid] = node;
            }
        }

        return found;
    }

    /// <summary>One node read by itself, or null when Proton says it does not exist.</summary>
    /// <exception cref="InvalidDataException">Proton answered with another node, which is no answer about the one asked for.</exception>
    public static async Task<DriveNode?> ReadOneAsync(this IDriveNodes drive, string uid, CancellationToken cancellationToken)
    {
        var node = await drive.GetAsync(uid, cancellationToken).ConfigureAwait(false);
        return node is null || node.Uid == uid ? node : throw new InvalidDataException("Proton Drive returned a different item from the one requested");
    }
}
