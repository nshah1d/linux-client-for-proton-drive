using System.Runtime.CompilerServices;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>
/// A root's current exclusion rules, read by the filters on both sides. The rules change only between passes, so no
/// pass sees one side filtered by a rule the other side does not yet apply.
/// </summary>
public sealed class ExclusionScope
{
    private volatile ExclusionRules _rules = ExclusionRules.None;

    /// <summary>
    /// Gets or sets the rules. Setting them forgets what either side last showed as excluded, because the next pass reads
    /// both sides whole under the new rules.
    /// </summary>
    public ExclusionRules Rules
    {
        get => _rules;
        set
        {
            _rules = value;
            Local.Clear();
            Remote.Clear();
        }
    }

    /// <summary>Gets the excluded objects the local side has shown.</summary>
    public ExcludedObjects Local { get; } = new();

    /// <summary>Gets the excluded objects the remote side has shown.</summary>
    public ExcludedObjects Remote { get; } = new();

    /// <summary>
    /// Every excluded object either side has shown, each once: the object a rule matches, never the objects inside an
    /// excluded folder, which neither side lists.
    /// </summary>
    public IReadOnlyCollection<string> Excluded =>
        Local.Paths.Union(Remote.Paths, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Whether a path relative to the root is excluded; an empty path is the root, which never is.</summary>
    public bool Excludes(string? relativePath, bool isDirectory) =>
        !string.IsNullOrEmpty(relativePath) && _rules.IsExcluded(relativePath, isDirectory);
}

/// <summary>
/// The excluded objects one side has shown, by the path of the object a rule matches, so status can list what is kept out
/// of synchronisation instead of leaving it silent.
/// </summary>
/// <remarks>
/// A listing of a folder replaces what that folder last showed, and an object deleted at an excluded path is forgotten,
/// so the record follows each side as the engine reads it; a whole read of both sides after every rule change rebuilds it.
/// </remarks>
public sealed class ExcludedObjects
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _paths = new(StringComparer.Ordinal);

    public IEnumerable<string> Paths => _paths.Keys;

    internal void Record(string path) => _paths[path] = 0;

    internal void Forget(string path) => _paths.TryRemove(path, out _);

    /// <summary>Forgets what the folder at a path showed directly inside it, before the folder is listed again.</summary>
    internal void ClearFolder(string folder)
    {
        foreach (var path in _paths.Keys)
        {
            if ((Path.GetDirectoryName(path) ?? string.Empty) == folder)
            {
                _paths.TryRemove(path, out _);
            }
        }
    }

    internal void Clear() => _paths.Clear();
}

/// <summary>
/// One side's client as the engine sees it under exclusion rules: excluded objects are left out of every listing, and a
/// deletion the engine asks for at an excluded path changes nothing and is reported done.
/// </summary>
/// <remarks>
/// <para>
/// The engine reads an object it knew that leaves a listing as deleted, and carries the deletion to the other side. When
/// a rule covers objects both sides hold, both sides drop them from their listings, the engine asks each side to delete
/// what the other no longer shows, and both requests land here at the excluded path and do nothing. Both copies stay,
/// whichever side the engine reads first.
/// </para>
/// <para>
/// Paths are the engine's own, built from its tree for every request; a listed child's path is its parent's path and
/// its name, because a client need not report one. A deletion at an included path is passed on untouched, as is every
/// other request.
/// </para>
/// </remarks>
public sealed class ExcludingFileSystemClient<TId>(IFileSystemClient<TId> origin, ExclusionScope scope, ExcludedObjects shown) : FileSystemClientDecoratorBase<TId>(origin)
    where TId : IEquatable<TId>
{
    public override async IAsyncEnumerable<NodeInfo<TId>> EnumerateAsync(NodeInfo<TId> info, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var parent = info.Path ?? string.Empty;
        if (!info.IsEmpty)
        {
            shown.ClearFolder(parent);
        }

        await foreach (var child in base.EnumerateAsync(info, cancellationToken).ConfigureAwait(false))
        {
            // The listing of the root's own entry names the root, which no rule can match.
            var path = info.IsEmpty ? string.Empty : parent.Length == 0 ? child.Name : $"{parent}/{child.Name}";
            if (!scope.Excludes(path, child.Attributes.HasFlag(FileAttributes.Directory)))
            {
                yield return child;
            }
            else
            {
                shown.Record(path);
            }
        }
    }

    public override Task DeleteAsync(NodeInfo<TId> info, CancellationToken cancellationToken) =>
        Absorbed(info) ? Task.CompletedTask : base.DeleteAsync(info, cancellationToken);

    public override Task DeletePermanentlyAsync(NodeInfo<TId> info, CancellationToken cancellationToken) =>
        Absorbed(info) ? Task.CompletedTask : base.DeletePermanentlyAsync(info, cancellationToken);

    private bool Absorbed(NodeInfo<TId> info) => scope.Excludes(info.Path, info.Attributes.HasFlag(FileAttributes.Directory));
}

/// <summary>
/// One side's event source as the engine sees it under exclusion rules: entries about excluded paths are dropped, so a
/// change inside an excluded folder neither uploads nor downloads.
/// </summary>
/// <remarks>
/// <para>
/// A move from an included path into an excluded one is the object leaving the synchronised set, as a move out of the
/// root is for Proton's own clients: the engine is told the object departed, and carries that to the other side as a
/// deletion, which Proton keeps in its Trash and this client keeps in its recovery area, while the moved object stays
/// where it was put. A source reports a move by the object's identity at its new path, so any entry that may be a move
/// and lands at an excluded path is passed on as a departure carrying the identity; the engine places entries by
/// identity, and one naming an object it never knew, such as a file always inside the excluded folder, changes nothing.
/// A departure whose object arrived at an excluded path is passed on, and the arrival dropped. Holding the other side's
/// copy in place instead would leave the engine believing the object deleted while a whole read showed it again, and
/// the engine would bring it back to the path it left.
/// </para>
/// <para>
/// An entry without a path, such as a deletion Proton reports by identity alone, is passed on: the engine places it by
/// identity, and an object it does not know is ignored. Skipped and failed readings are always passed on.
/// </para>
/// </remarks>
public sealed class ExcludingEventLog<TId> : IEventLogClient<TId>
    where TId : IEquatable<TId>
{
    private readonly IEventLogClient<TId> _inner;
    private readonly ExclusionScope _scope;
    private readonly ExcludedObjects _shown;

    public ExcludingEventLog(IEventLogClient<TId> inner, ExclusionScope scope, ExcludedObjects shown)
    {
        _inner = inner;
        _scope = scope;
        _shown = shown;
        _inner.LogEntriesReceived += OnEntries;
    }

    public event EventHandler<EventLogEntriesReceivedEventArgs<TId>>? LogEntriesReceived;

    public void Enable() => _inner.Enable();

    public void Disable() => _inner.Disable();

    public Task GetEventsAsync() => _inner.GetEventsAsync();

    /// <summary>
    /// The entries the engine may see from a batch under the current rules. The excluded objects the dropped entries
    /// name are recorded as shown, by the path a rule matches, and an excluded object deleted is forgotten.
    /// </summary>
    internal static List<EventLogEntry<TId>> Filter(IReadOnlyCollection<EventLogEntry<TId>> entries, ExclusionScope scope, ExcludedObjects shown)
    {
        var rules = scope.Rules;
        if (rules.IsEmpty)
        {
            return [.. entries];
        }

        foreach (var entry in entries.Where(entry => entry.Path is not null && entry.ChangeType is not (EventLogChangeType.Skipped or EventLogChangeType.Error)))
        {
            var isDirectory = entry.Attributes.HasFlag(FileAttributes.Directory);
            if (entry.OldPath is { } oldPath && rules.ExcludedAncestor(oldPath, isDirectory) is { } left && left.Length == oldPath.Length)
            {
                // The excluded object itself moved away from the path a rule matched.
                shown.Forget(left);
            }

            if (rules.ExcludedAncestor(entry.Path!, isDirectory) is not { } excluded)
            {
                continue;
            }

            if (entry.ChangeType is EventLogChangeType.DeletedOrMovedFrom or EventLogChangeType.Deleted)
            {
                // Only the excluded object's own deletion removes it; a deletion inside an excluded folder leaves the folder.
                if (excluded.Length == entry.Path!.Length)
                {
                    shown.Forget(excluded);
                }
            }
            else
            {
                shown.Record(excluded);
            }
        }

        bool Excluded(EventLogEntry<TId> entry, string? path) => scope.Excludes(path, entry.Attributes.HasFlag(FileAttributes.Directory));

        // An object reported departing in the same batch is already passed on; its arrival is not a second departure.
        var departing = entries
            .Where(entry => entry.ChangeType is EventLogChangeType.DeletedOrMovedFrom or EventLogChangeType.Deleted && entry.Id is not null)
            .Select(entry => entry.Id!)
            .ToHashSet();
        var kept = new List<EventLogEntry<TId>>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.ChangeType is EventLogChangeType.Skipped or EventLogChangeType.Error || entry.Path is null || !Excluded(entry, entry.Path))
            {
                kept.Add(entry);
            }
            else if (entry.Id is not null && !departing.Contains(entry.Id)
                && entry.ChangeType is EventLogChangeType.ChangedOrMoved or EventLogChangeType.Moved or EventLogChangeType.CreatedOrMovedTo
                && (entry.OldPath is null || !Excluded(entry, entry.OldPath)))
            {
                // The object may have moved here from a synchronised path; the engine is told it departed, by its identity.
                kept.Add(entry with { ChangeType = EventLogChangeType.DeletedOrMovedFrom, Path = entry.OldPath, OldPath = null });
            }
        }

        return kept;
    }

    /// <summary>
    /// Passes every batch on, even one left empty, carrying its acknowledgement: a source commits its cursor only when
    /// the engine reports the batch processed, so a batch withheld here would hold the cursor back for ever.
    /// </summary>
    private void OnEntries(object? sender, EventLogEntriesReceivedEventArgs<TId> batch)
    {
        var kept = Filter(batch.Entries, _scope, _shown);
        LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<TId>(kept, batch.ConsiderEventsProcessed) { VolumeId = batch.VolumeId, Scope = batch.Scope });
    }
}
