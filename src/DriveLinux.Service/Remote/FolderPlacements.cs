namespace DriveLinux.Service.Remote;

/// <summary>
/// The folders of one root recently read from Proton live, out of Trash and with names and keys that verified, each with
/// its parent and name as read, so that proving an object lies beneath the root, or finding a changed node's path, reads
/// from Proton only the folders on the way that are not held. Without it every change at depth d costs d requests for
/// the folders above it, read again for the next change in the same folder.
/// </summary>
/// <remarks>
/// <para>
/// A walk through held folders answers as a walk of reads made within <see cref="Lifetime"/>, so a folder moved out of
/// the root or into Trash on the web is seen at the latest that long after the change. Sooner, in practice: the root's
/// event source forgets every node its feed reports changed before it places anything, and a walk from below a changed
/// folder passes through that folder, which is then read again, so forgetting the changed node alone is enough. The
/// client's own moves and removals forget their node at once, and a whole read of the root, or a feed that lost
/// continuity, forgets everything.
/// </para>
/// <para>
/// Only the root's file-system client and event source use it. The inspector, which confirms deletions and settles
/// attempts, reads Proton every time, because its answers decide whether anything local is removed.
/// </para>
/// </remarks>
internal sealed class FolderPlacements(TimeProvider clock)
{
    /// <summary>How long a folder read from Proton is relied on without being read again.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    /// <summary>The fewest folders held before expired ones are swept out.</summary>
    private const int SweepFloor = 1024;

    private readonly Dictionary<string, (DriveNode Folder, long ReadAt)> _folders = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    // The event source reads the whole volume's feed, so folders outside the root are held as well; expired folders are
    // swept whenever the count doubles past the last sweep, so what is held stays within twice the folders read in one
    // lifetime, at a cost spread over the insertions that grew it.
    private int _sweepAt = SweepFloor;

    /// <summary>How many folders are held, expired ones not yet swept among them.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _folders.Count;
            }
        }
    }

    /// <summary>The folder as last read, while it is younger than <see cref="Lifetime"/>; otherwise null.</summary>
    public DriveNode? Fresh(string uid)
    {
        lock (_gate)
        {
            if (!_folders.TryGetValue(uid, out var held))
            {
                return null;
            }

            if (clock.GetElapsedTime(held.ReadAt) < Lifetime)
            {
                return held.Folder;
            }

            _folders.Remove(uid);
            return null;
        }
    }

    /// <summary>Holds a node just read from Proton, if it is a live folder whose name and keys verified; anything else is forgotten.</summary>
    public void Remember(DriveNode? node, string uid)
    {
        lock (_gate)
        {
            if (node is { IsFolder: true, IsTrashed: false } && node.Authorship != Authorship.Failed && node.Uid == uid)
            {
                _folders[uid] = (node, clock.GetTimestamp());
                if (_folders.Count >= _sweepAt)
                {
                    foreach (var expired in _folders.Where(pair => clock.GetElapsedTime(pair.Value.ReadAt) >= Lifetime).Select(pair => pair.Key).ToList())
                    {
                        _folders.Remove(expired);
                    }

                    _sweepAt = Math.Max(SweepFloor, _folders.Count * 2);
                }
            }
            else
            {
                _folders.Remove(uid);
            }
        }
    }

    public void Forget(string uid)
    {
        lock (_gate)
        {
            _folders.Remove(uid);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _folders.Clear();
        }
    }

    /// <summary>The folder from what is held while fresh, read from Proton and held otherwise.</summary>
    public async Task<DriveNode?> FolderAsync(IDriveNodes drive, string uid, CancellationToken cancellationToken)
    {
        if (Fresh(uid) is { } held)
        {
            return held;
        }

        var node = await drive.GetAsync(uid, cancellationToken).ConfigureAwait(false);
        Remember(node, uid);
        return node;
    }
}
