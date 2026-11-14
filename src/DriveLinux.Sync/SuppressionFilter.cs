using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>
/// Stands between the remote event source and the engine so that an object this client removed is not brought back by
/// delayed or replayed remote evidence while the root's mapping lasts, and a file or an empty folder this client created
/// whose answer was lost is not presented as someone else's.
/// </summary>
/// <remarks>
/// <para>
/// The engine keeps no record of a removal once it settles. An update for the removed object that arrives later, from a
/// delayed event or a replayed cursor, reads to it as an object it has never seen, and if the service still serves the
/// trashed object by its identity the engine downloads it into the place it was removed from. Every remote removal is
/// recorded in the operation journal before it is sent; an entry other than a deletion about a recorded object is
/// checked against the remote. A trashed object's entry is dropped. A live object was restored on the web, which ends
/// the suppression and lets the entry through. An object gone for good can no longer be served or replayed into
/// anything, so its record retires, which is the only point at which a record ends without a restore.
/// </para>
/// <para>
/// The same filter holds back a file created by one of this client's own uploads whose answer was lost, so that its
/// outcome is uncertain. Such a node is the engine's own work, which it has not yet been told of; delivered as an event,
/// it would read as another object at the name the engine is uploading to, and the engine would rename its own file as
/// a clash and upload it again. An entry about a file under the folder of an uncertain create is checked against the
/// remote, and dropped when the node carries that create's attempt identifier; the engine's retried upload then adopts
/// it, as a listing that leaves the node out does. A folder carries no identifier, so an entry about a folder at an
/// uncertain folder create's name is dropped only while that folder is empty, which is the client's own unfinished work;
/// a folder holding anything is passed on, whoever made it.
/// </para>
/// <para>
/// An answer that cannot be read holds the batch and every later one, so nothing is passed on the strength of a
/// lookup that may only mean lost access, and the feed is read only once nothing is held: what Proton reports
/// meanwhile waits at Proton, behind the feed's cursor, rather than in memory, however long the hold lasts. A stop
/// ends the remote reads and leaves the batch held. Entries about objects inside a removed folder carry a parent the
/// engine no longer knows, which it ignores, so only the removed objects themselves need records.
/// </para>
/// </remarks>
internal sealed class SuppressionFilter : IEventLogClient<string>, ICancellableEventSource
{
    private readonly IEventLogClient<string> _inner;
    private readonly IRemoteInspector _inspector;
    private readonly OperationJournal _journal;
    private readonly int _rootId;
    private readonly string _epoch;
    private readonly TimeProvider _time;
    private readonly List<EventLogEntriesReceivedEventArgs<string>> _received = [];
    private readonly Queue<EventLogEntriesReceivedEventArgs<string>> _held = new();
    private CancellationToken _cancellation;

    public SuppressionFilter(IEventLogClient<string> inner, IRemoteInspector inspector, OperationJournal journal, int rootId, string epoch, TimeProvider time)
    {
        _inner = inner;
        _inspector = inspector;
        _journal = journal;
        _rootId = rootId;
        _epoch = epoch;
        _time = time;
        _inner.LogEntriesReceived += (_, batch) => _received.Add(batch);
    }

    public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

    /// <summary>Gets the batches held because an entry in the first of them could not be checked against the remote.</summary>
    public int HeldBatches => _held.Count;

    public void Enable() => _inner.Enable();

    public void Disable() => _inner.Disable();

    public void UseCancellation(CancellationToken cancellationToken) => _cancellation = cancellationToken;

    public async Task GetEventsAsync()
    {
        var cancellation = _cancellation;
        try
        {
            if (!await PassHeldAsync(cancellation).ConfigureAwait(false))
            {
                return;
            }

            await _inner.GetEventsAsync().ConfigureAwait(false);
            foreach (var batch in _received)
            {
                _held.Enqueue(batch);
            }

            _received.Clear();
            await PassHeldAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The engine is not asked to handle a cancellation it never requested; the batch being checked stays held.
        }
    }

    /// <summary>Passes on held batches in order until one cannot be checked; true when none is left held.</summary>
    private async Task<bool> PassHeldAsync(CancellationToken cancellationToken)
    {
        while (_held.TryPeek(out var batch))
        {
            var entries = await FilterAsync(batch, cancellationToken).ConfigureAwait(false);
            if (entries is null)
            {
                return false;
            }

            _held.Dequeue();
            LogEntriesReceived?.Invoke(
                this,
                entries.Count == batch.Entries.Count
                    ? batch
                    : new EventLogEntriesReceivedEventArgs<string>(entries, batch.ConsiderEventsProcessed) { VolumeId = batch.VolumeId, Scope = batch.Scope });
        }

        return true;
    }

    /// <summary>
    /// Ends the suppression of every object Proton reports gone for good, reading the root's active suppressions a page at
    /// a time and each page's objects in one call. No update about such an object may ever arrive to end its record here,
    /// once it is emptied from Trash, and it can no longer be served or replayed into anything. An object still in Trash
    /// keeps its record. Returns false when an answer could not be read, which stops the sweep with every record it had
    /// not yet answered for kept.
    /// </summary>
    public async Task<bool> RetireGoneAsync(CancellationToken cancellationToken)
    {
        for (long after = 0; ;)
        {
            var page = _journal.Suppressions.ActivePage(_rootId, _epoch, after, SuppressionRecords.IdentitiesPerStatement);
            if (page.Count == 0)
            {
                return true;
            }

            var looked = await _inspector.LookupManyAsync([.. page.Select(record => record.RemoteId)], cancellationToken).ConfigureAwait(false);
            foreach (var (_, remoteId) in page)
            {
                switch (RemoteLookup.AnswerFor(looked, remoteId).Kind)
                {
                    case RemoteLookupKind.Unreadable:
                        return false;

                    case RemoteLookupKind.Absent:
                        _journal.Suppressions.End(_rootId, _epoch, remoteId, "gone for good from the remote", _time.GetUtcNow());
                        break;
                }
            }

            after = page[^1].Row;
        }
    }

    private static bool CanBringBack(EventLogEntry<string> entry) =>
        entry.ChangeType is not (EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom or EventLogChangeType.Skipped or EventLogChangeType.Error);

    /// <summary>The batch's entries without stale evidence about removed objects, or null when one cannot be checked.</summary>
    private async Task<List<EventLogEntry<string>>?> FilterAsync(EventLogEntriesReceivedEventArgs<string> batch, CancellationToken cancellationToken)
    {
        var suppressed = _journal.Suppressions.ActiveAmong(_rootId, _epoch, [.. batch.Entries.Where(entry => CanBringBack(entry) && entry.Id is not null).Select(entry => entry.Id!)]);
        var uncertain =_journal.Attempts.UncertainForRoot(_rootId).Where(attempt => attempt.Kind is AttemptKind.CreateFile or AttemptKind.CreateFolder).ToArray();
        if (suppressed.Count == 0 && uncertain.Length == 0)
        {
            return [.. batch.Entries];
        }

        var kept = new List<EventLogEntry<string>>(batch.Entries.Count);
        var ended = new HashSet<string>(StringComparer.Ordinal);

        // Every object the batch needs read from the remote is read in one call, the nodes in batches and each folder above
        // them once, because a batch can carry many updates about removed objects, as a feed carrying a client's own
        // earlier changes does, and a read per object costs a request for it and one for every folder above it.
        var uncertainTargets = uncertain.Select(attempt => attempt.Target).ToHashSet(StringComparer.Ordinal);
        var uncertainIds = uncertain.Select(attempt => attempt.AttemptId).ToHashSet(StringComparer.Ordinal);
        var uncertainFolders = uncertain.Where(attempt => attempt.Kind == AttemptKind.CreateFolder).Select(attempt => (attempt.Target, attempt.Name)).ToHashSet();
        bool OursToCheck(EventLogEntry<string> entry) =>
            CanBringBack(entry) && entry is { Id: not null, ParentId: { } parent } && uncertainTargets.Contains(parent);
        var toRead = batch.Entries
            .Where(entry => entry.Id is not null && (OursToCheck(entry) || (CanBringBack(entry) && suppressed.Contains(entry.Id!))))
            .Select(entry => entry.Id!)
            .ToHashSet(StringComparer.Ordinal);
        var looked = toRead.Count == 0
            ? new Dictionary<string, RemoteLookup>(StringComparer.Ordinal)
            : await _inspector.LookupManyAsync(toRead, cancellationToken).ConfigureAwait(false);

        foreach (var entry in batch.Entries)
        {
            if (OursToCheck(entry))
            {
                var ours = RemoteLookup.AnswerFor(looked, entry.Id!);
                if (ours.Kind == RemoteLookupKind.Unreadable)
                {
                    return null;
                }

                if (ours.Node?.AttemptId is { } attemptId && uncertainIds.Contains(attemptId))
                {
                    continue;
                }

                if (ours.Node is { IsDirectory: true } folder && uncertainFolders.Contains((entry.ParentId!, folder.Name)))
                {
                    var listing = await _inspector.ChildrenByNameAsync(folder.Id, cancellationToken).ConfigureAwait(false);
                    if (listing.Kind == RemoteLookupKind.Unreadable)
                    {
                        return null;
                    }

                    if (listing is { Kind: RemoteLookupKind.Live, Children.Count: 0 })
                    {
                        continue;
                    }
                }
            }

            if (!CanBringBack(entry) || entry.Id is not { } id || !suppressed.Contains(id) || ended.Contains(id))
            {
                kept.Add(entry);
                continue;
            }

            var lookup = RemoteLookup.AnswerFor(looked, id);
            switch (lookup.Kind)
            {
                case RemoteLookupKind.Unreadable:
                    return null;

                case RemoteLookupKind.Live:
                    _journal.Suppressions.End(_rootId, _epoch, id, "restored on the remote", _time.GetUtcNow());
                    ended.Add(id);
                    kept.Add(entry);
                    break;

                case RemoteLookupKind.Absent:
                    _journal.Suppressions.End(_rootId, _epoch, id, "gone for good from the remote", _time.GetUtcNow());
                    break;
            }
        }

        return kept;
    }
}
