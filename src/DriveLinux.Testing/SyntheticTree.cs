using System.Security.Cryptography;

namespace DriveLinux.Testing;

/// <summary>One file or folder in a synthetic replica.</summary>
public sealed class SyntheticNode<TId>
    where TId : IEquatable<TId>
{
    public required TId Id { get; init; }

    public SyntheticNode<TId>? Parent { get; set; }

    public required string Name { get; set; }

    public bool IsDirectory { get; init; }

    public byte[] Content { get; set; } = [];

    public DateTime LastWriteTimeUtc { get; set; }

    public string? RevisionId { get; set; }

    /// <summary>Which trashing of the tree last moved this node to Trash, as Proton's trash time tells one trashing from another.</summary>
    public long Trashing { get; set; }

    /// <summary>Gets or sets the attempt identifier the latest revision carried, as Proton keeps it in signed metadata.</summary>
    public string? AttemptId { get; set; }

    public List<SyntheticNode<TId>> Children { get; } = [];

    public string RelativePath(SyntheticNode<TId> root)
    {
        var names = new Stack<string>();
        for (var node = this; node is not null && !ReferenceEquals(node, root); node = node.Parent)
        {
            names.Push(node.Name);
        }

        return string.Join('/', names);
    }
}

/// <summary>
/// In-memory directory tree with stable identities. Identities are never reused, so a recreated object at
/// the same path is distinguishable from the original, as it is on a real file system or the Drive service.
/// </summary>
public sealed class SyntheticTree<TId>
    where TId : IEquatable<TId>
{
    private readonly Func<TId> _nextId;
    private readonly Func<string?> _nextRevision;
    private readonly Dictionary<TId, SyntheticNode<TId>> _byId = [];
    private readonly Dictionary<TId, SyntheticNode<TId>> _trashed = [];

    public SyntheticTree(Func<TId> nextId, Func<string?> nextRevision, DateTime clock)
    {
        _nextId = nextId;
        _nextRevision = nextRevision;
        Now = clock;
        Root = NewNode(null, "root", isDirectory: true);
    }

    private long _trashings;

    public SyntheticNode<TId> Root { get; }

    /// <summary>Gets or sets the time stamped on created and changed objects; advanced explicitly by the scenario.</summary>
    public DateTime Now { get; set; }

    public SyntheticNode<TId>? Find(TId id) => _byId.GetValueOrDefault(id);

    /// <summary>Finds a node removed from the namespace, which stays readable as an object in Trash.</summary>
    public SyntheticNode<TId>? FindTrashed(TId id) => _trashed.GetValueOrDefault(id);

    /// <summary>The nodes moved to Trash themselves, as Proton's Trash lists them: every trashed node whose parent is not trashed with it.</summary>
    public IReadOnlyList<SyntheticNode<TId>> TrashedRoots() =>
        [.. _trashed.Values.Where(node => node.Parent is null || !_trashed.ContainsKey(node.Parent.Id))];

    public SyntheticNode<TId>? FindPath(SyntheticNode<TId> start, string relativePath)
    {
        var node = start;
        foreach (var name in relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node.Children.FirstOrDefault(c => c.Name == name);
            if (node is null)
            {
                return null;
            }
        }

        return node;
    }

    public SyntheticNode<TId> Folder(SyntheticNode<TId> parent, string name) => Attach(parent, NewNode(parent, name, isDirectory: true));

    public SyntheticNode<TId> File(SyntheticNode<TId> parent, string name, byte[] content)
    {
        var node = NewNode(parent, name, isDirectory: false);
        node.Content = content;
        node.RevisionId = _nextRevision();
        return Attach(parent, node);
    }

    public void Write(SyntheticNode<TId> file, byte[] content)
    {
        file.Content = content;
        file.LastWriteTimeUtc = Now;
        file.RevisionId = _nextRevision();
    }

    public void Move(SyntheticNode<TId> node, SyntheticNode<TId> newParent, string newName)
    {
        node.Parent!.Children.Remove(node);
        node.Parent.LastWriteTimeUtc = Now;
        node.Name = newName;
        node.Parent = newParent;
        newParent.Children.Add(node);
        newParent.LastWriteTimeUtc = Now;
    }

    /// <summary>Detaches a node and its descendants from the namespace and forgets their identities.</summary>
    public int Remove(SyntheticNode<TId> node)
    {
        node.Parent?.Children.Remove(node);
        if (node.Parent is not null)
        {
            node.Parent.LastWriteTimeUtc = Now;
        }

        node.Trashing = ++_trashings;
        return Forget(node);
    }

    /// <summary>Restores a trashed node and its descendants under a live parent, as a restore from the web's Trash does.</summary>
    public void Restore(SyntheticNode<TId> node, SyntheticNode<TId> parent)
    {
        Remember(node);
        node.Parent = parent;
        Attach(parent, node);
    }

    /// <summary>Removes a trashed node and its descendants for good, as emptying the web's Trash does.</summary>
    public void Purge(SyntheticNode<TId> node)
    {
        _trashed.Remove(node.Id);
        foreach (var child in node.Children)
        {
            Purge(child);
        }
    }

    /// <summary>
    /// Path-to-digest map of the whole tree beneath the root: folders map to "dir", files to the SHA-256 of
    /// their bytes. Two replicas converge when their maps are equal.
    /// </summary>
    public SortedDictionary<string, string> Snapshot()
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        Walk(Root);
        return map;

        void Walk(SyntheticNode<TId> node)
        {
            foreach (var child in node.Children)
            {
                var path = child.RelativePath(Root);
                map[path] = child.IsDirectory ? "dir" : Convert.ToHexStringLower(SHA256.HashData(child.Content));
                if (child.IsDirectory)
                {
                    Walk(child);
                }
            }
        }
    }

    private SyntheticNode<TId> NewNode(SyntheticNode<TId>? parent, string name, bool isDirectory)
    {
        var node = new SyntheticNode<TId> { Id = _nextId(), Name = name, IsDirectory = isDirectory, Parent = parent, LastWriteTimeUtc = Now };
        _byId.Add(node.Id, node);
        return node;
    }

    private SyntheticNode<TId> Attach(SyntheticNode<TId> parent, SyntheticNode<TId> node)
    {
        parent.Children.Add(node);
        parent.LastWriteTimeUtc = Now;
        return node;
    }

    private void Remember(SyntheticNode<TId> node)
    {
        _trashed.Remove(node.Id);
        _byId[node.Id] = node;
        foreach (var child in node.Children)
        {
            Remember(child);
        }
    }

    private int Forget(SyntheticNode<TId> node)
    {
        var count = 1;
        _byId.Remove(node.Id);
        _trashed[node.Id] = node;
        foreach (var child in node.Children)
        {
            count += Forget(child);
        }

        return count;
    }
}
