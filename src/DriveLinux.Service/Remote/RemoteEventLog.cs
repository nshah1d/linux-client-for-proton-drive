using DriveLinux.Sync;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared;
using Proton.Drive.Shared.Repository;

namespace DriveLinux.Service.Remote;

/// <summary>
/// The engine's remote event source over the change feed of the volume holding the root. Each change is read back as
/// the node now stands and delivered as the entry the engine and the deletion guard expect: its parent, name, kind,
/// revision and claimed size, and its path relative to the root. The cursor is recorded only when the engine reports a
/// batch processed, so a batch that is held, cut short by a crash or never processed is read again.
/// </summary>
/// <remarks>
/// <para>
/// With no recorded cursor, the latest change is taken as the starting point first and the root is then read whole, so
/// nothing changed in between can be missed. A loss of continuity is answered the same way.
/// </para>
/// <para>
/// A node beneath the root is reported deleted when it, or a folder between it and the root, is in Trash, and changed
/// or moved otherwise. A node whose parents never reach the root is reported by identity as gone from view, which the
/// engine ignores unless it held the node and treats as a move out of the root if it did. A live node whose name, or
/// whose path, cannot be decrypted asks for the root to be read whole, where the listing that holds it fails visibly
/// rather than losing it.
/// </para>
/// <para>
/// A change that cannot be read stops the reading at that change, after delivering what came before it, and is
/// reported through <see cref="Problem"/>, as are the loss of access to the volume's changes and a root that has gone
/// to Trash; nothing past such a change is delivered until it can be read.
/// </para>
/// <para>
/// Reading stops when the pass it serves is cancelled, as a service stopping at the end of its grace cancels it. What
/// was delivered before the stop stays delivered, and the cursor stays where the engine last processed it, so the
/// next reading continues from there.
/// </para>
/// </remarks>
/// <param name="drive">The remote Drive the change feed and the changed nodes are read from.</param>
/// <param name="rootUid">The identity of the root's remote folder, whose feed is read and beneath which every change is placed.</param>
/// <param name="volumeId">The volume every batch of entries is reported under.</param>
/// <param name="placements">The root's folders recently read live, shared with its file-system client: this source forgets every node its feed reports changed, and everything when it reads the root whole.</param>
internal sealed class RemoteEventLog(IDriveNodes drive, string rootUid, int volumeId, FolderPlacements? placements = null) : IEventLogClient<string>, IEngineCursorSource, IEventSourceStatus, IRemoteWholeRead, ICancellableEventSource, IRemoteHandOver
{
    private readonly Lock _handOverGate = new();
    private readonly List<VerifierCandidate> _handOver = [];
    private bool _wholeReadDelivered;

    public void HandOver(IReadOnlyCollection<VerifierCandidate> differences)
    {
        lock (_handOverGate)
        {
            foreach (var difference in differences)
            {
                if (!_handOver.Exists(waiting => waiting.Id == difference.Id))
                {
                    _handOver.Add(difference);
                }
            }
        }
    }

    public int AwaitingHandOver
    {
        get
        {
            lock (_handOverGate)
            {
                return _handOver.Count;
            }
        }
    }

    /// <summary>The property in the engine's remote adapter database holding the cursor of the last batch processed.</summary>
    public const string CursorKey = "DriveLinux.RemoteEventCursor";

    /// <summary>
    /// The property recording that the root is to be read whole at the next reading. It is cleared only when the engine
    /// reports the whole read processed, so a request outlives a restart before then.
    /// </summary>
    public const string WholeReadKey = "DriveLinux.RemoteWholeReadPending";

    /// <summary>The most entries delivered in one batch.</summary>
    private const int BatchSize = 100;

    /// <summary>The deepest ancestry walked to place a node beneath the root.</summary>
    private const int MaxDepth = 512;

    private IPropertyRepository? _store;
    private IPropertyRepository? _storeOnScheduler;
    private string? _delivered;
    private bool _enabled;
    private bool _wholeRead;
    private CancellationToken _cancellation;

    public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

    public string? Problem { get; private set; }

    /// <summary>Takes the engine's property store; the cursor is read from it again before the next read of changes.</summary>
    public void UseCursorStore(IPropertyRepository properties, IPropertyRepository onScheduler)
    {
        _store = properties;
        _storeOnScheduler = onScheduler;
        _delivered = null;
    }

    public void Enable() => _enabled = true;

    public void UseCancellation(CancellationToken cancellationToken) => _cancellation = cancellationToken;

    public WholeReads WholeReads { get; } = new();

    public void RequestWholeRead(WholeReadCause cause)
    {
        if (!WholeReads.Request(cause))
        {
            return;
        }

        _wholeRead = true;
        try
        {
            _store?.Set(WholeReadKey, WholeReads.Mark());
        }
        catch (FaultyStateException)
        {
            // The request stands in memory. A store the engine has faulted fails the root at its next pass, with the reason.
        }
    }

    public void Disable() => _enabled = false;

    public async Task GetEventsAsync()
    {
        if (!_enabled)
        {
            return;
        }

        var store = _store ?? throw new InvalidOperationException("Couldn't find the saved position in Proton Drive's changes");
        var cancellation = _cancellation;
        try
        {
            if (_wholeRead || WholeReads.Restore(store.Get<string>(WholeReadKey)))
            {
                store.Set(WholeReadKey, WholeReads.Mark());
                _wholeRead = false;
                await StartAsync(_storeOnScheduler!, cause: null, cancellation).ConfigureAwait(false);
                Problem = null;
            }
            else if ((_delivered ??= store.Get<string>(CursorKey)) is { } cursor)
            {
                _wholeReadDelivered = false;
                Problem = await ReadAsync(_storeOnScheduler!, cursor, cancellation).ConfigureAwait(false);

                // Differences go only after the feed has been read to the present, and never beside a whole read, which
                // brings the engine whatever they would.
                if (Problem is null && !_wholeReadDelivered)
                {
                    await HandOverAsync(cancellation).ConfigureAwait(false);
                }
            }
            else
            {
                await StartAsync(_storeOnScheduler!, WholeReadCause.NoCursor, cancellation).ConfigureAwait(false);
                Problem = null;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The engine is not asked to handle a cancellation it never requested; the stop is reported as work outstanding.
            Problem = "Checking Proton Drive changes was interrupted. It will continue from the last change checked";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Problem = $"Couldn't check Proton Drive changes: {exception.Message}";
        }
    }

    /// <summary>
    /// Takes the latest change as the cursor and delivers it with a request to read the root whole, for the causes waiting
    /// and, when the source reads whole on its own account, <paramref name="cause"/>.
    /// </summary>
    private async Task StartAsync(IPropertyRepository onScheduler, WholeReadCause? cause, CancellationToken cancellationToken)
    {
        placements?.Clear();
        string? latest = null;
        await foreach (var change in drive.ChangesAsync(rootUid, cursor: null, cancellationToken).ConfigureAwait(false))
        {
            latest = change.Id;
        }

        var start = latest ?? throw new InvalidOperationException("Proton Drive didn't return a starting point for checking changes");
        WholeReads.Delivered(DateTimeOffset.UtcNow, cause);
        Deliver(onScheduler, [new EventLogEntry<string>(EventLogChangeType.Skipped)], start);
    }

    /// <summary>
    /// Delivers every change after the cursor in batches; the problem that stopped the reading, or null. The nodes of a
    /// window of changes are read together in one batched request, because every root reads its volume's whole feed and
    /// a node at a time would cost a round trip for each change anywhere in the volume. A window whose batched read
    /// fails is read a node at a time instead, so a read that fails still stops the reading at its own change.
    /// </summary>
    private async Task<string?> ReadAsync(IPropertyRepository onScheduler, string cursor, CancellationToken cancellationToken)
    {
        var entries = new List<EventLogEntry<string>>();
        var ancestors = new Dictionary<string, DriveNode?>(StringComparer.Ordinal);
        var window = new List<DriveChange>();
        var reached = cursor;
        try
        {
            await foreach (var change in drive.ChangesAsync(rootUid, cursor, cancellationToken).ConfigureAwait(false))
            {
                switch (change.Kind)
                {
                    case DriveChangeKind.ContinuityLost:
                        if (await ResolveAsync().ConfigureAwait(false) is { } beforeLoss)
                        {
                            return beforeLoss;
                        }

                        placements?.Clear();

                        Flush();
                        WholeReads.Delivered(DateTimeOffset.UtcNow, WholeReadCause.ContinuityLost);
                        Deliver(onScheduler, [new EventLogEntry<string>(EventLogChangeType.Skipped)], change.Id);
                        reached = change.Id;
                        break;

                    case DriveChangeKind.ScopeAccessLost:
                        if (await ResolveAsync().ConfigureAwait(false) is { } beforeAccessLoss)
                        {
                            return beforeAccessLoss;
                        }

                        Flush();
                        return "Access to Proton Drive's changes was lost. Later changes won't be applied";

                    default:
                        window.Add(change);
                        if (window.Count >= BatchSize && await ResolveAsync().ConfigureAwait(false) is { } problem)
                        {
                            return problem;
                        }

                        break;
                }
            }

            if (await ResolveAsync().ConfigureAwait(false) is { } last)
            {
                return last;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Flush();
            return $"Couldn't check Proton Drive changes after {reached}: {FailureText.Describe(exception)}";
        }

        Flush();
        return null;

        // Turns the window's changes into entries in their order, its updated nodes read together first.
        async Task<string?> ResolveAsync()
        {
            if (window.Count == 0)
            {
                return null;
            }

            // Every node the window reports changed is forgotten before anything is placed, and the nodes read for it are
            // held as read, so no placement in this window or after it rests on an earlier reading of a changed folder.
            foreach (var change in window)
            {
                if (change.NodeUid is { } changed)
                {
                    placements?.Forget(changed);
                }
            }

            var nodes = await NodesAsync(window, cancellationToken).ConfigureAwait(false);
            if (nodes is not null && placements is not null)
            {
                foreach (var (uid, node) in nodes)
                {
                    placements.Remember(node, uid);
                }
            }

            foreach (var change in window)
            {
                switch (change.Kind)
                {
                    case DriveChangeKind.NodeDeleted:
                        entries.Add(new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = change.NodeUid, ParentId = change.ParentUid });
                        break;

                    case DriveChangeKind.NodeUpdated:
                        var node = nodes is null
                            ? await drive.ReadOneAsync(change.NodeUid!, cancellationToken).ConfigureAwait(false)
                            : nodes.GetValueOrDefault(change.NodeUid!);
                        var (entry, problem) = await EntryForAsync(change, node, ancestors, cancellationToken).ConfigureAwait(false);
                        if (problem is not null)
                        {
                            Flush();
                            window.Clear();
                            return problem;
                        }

                        if (entry is not null)
                        {
                            entries.Add(entry);
                        }

                        break;
                }

                reached = change.Id;
                if (entries.Count >= BatchSize)
                {
                    Flush();
                }
            }

            window.Clear();
            return null;
        }

        // An empty batch is still delivered when the cursor moved, so the cursor is recorded once the engine processes it.
        void Flush()
        {
            if (entries.Count > 0 || reached != _delivered)
            {
                Deliver(onScheduler, [.. entries], reached);
                entries.Clear();
            }
        }
    }

    /// <summary>
    /// The updated nodes of a window, read in one batched request with every node the batch left out read alone, so an
    /// update is never taken for a deletion; those Proton says it does not hold are left out. Null when a read fails, so
    /// each node is read on its own instead.
    /// </summary>
    private async Task<Dictionary<string, DriveNode>?> NodesAsync(List<DriveChange> window, CancellationToken cancellationToken)
    {
        var uids = window.Where(change => change.Kind == DriveChangeKind.NodeUpdated && change.NodeUid is not null)
            .Select(change => change.NodeUid!).Distinct(StringComparer.Ordinal).ToList();
        if (uids.Count == 0)
        {
            return new Dictionary<string, DriveNode>(StringComparer.Ordinal);
        }

        try
        {
            return await drive.ReadManyAsync(uids, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The entry for an updated node as it now stands: a deletion when it no longer exists, is in Trash or cannot be placed
    /// beneath the root, a move out when it lies outside, a request to read the root whole when its name or path cannot be
    /// read, none for the root itself, or the problem that stops the reading.
    /// </summary>
    /// <param name="change">The feed's change, whose identity and parent a deletion takes when the node no longer exists, and whose Trash flag counts as the node's.</param>
    /// <param name="node">The node as Proton now holds it, or null when Proton reports that it does not exist.</param>
    /// <param name="ancestors">The folders already read on the way to the root, by identity, which the reading shares across its changes and adds to.</param>
    /// <param name="cancellationToken">Ends the reads of the node's ancestors.</param>
    /// <param name="handOver">
    /// Whether the node is a difference handed over rather than a feed change: then a name that cannot be read gives no
    /// entry rather than a request to read the root whole.
    /// </param>
    private async Task<(EventLogEntry<string>? Entry, string? Problem)> EntryForAsync(DriveChange change, DriveNode? node, Dictionary<string, DriveNode?> ancestors, CancellationToken cancellationToken, bool handOver = false)
    {
        if (node is null)
        {
            return (new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = change.NodeUid, ParentId = change.ParentUid }, null);
        }

        if (node.Uid == rootUid)
        {
            return node.IsTrashed || change.IsTrashed
                ? (null, "The Proton Drive folder is in Trash. Later changes won't be applied")
                : (null, null);
        }

        var attributes = node.IsFolder ? FileAttributes.Directory : FileAttributes.Normal;
        var (placement, path, trashedBetween) = await PlaceAsync(node, ancestors, cancellationToken).ConfigureAwait(false);
        if (placement == Placement.Outside)
        {
            return (new EventLogEntry<string>(EventLogChangeType.DeletedOrMovedFrom) { Id = node.Uid, ParentId = node.ParentUid, Attributes = attributes }, null);
        }

        // A node whose parents cannot be followed to the root or to a top folder is not proved to have left; it is reported
        // as a deletion by identity alone, which the deletion guard confirms against the node itself before it passes, and
        // drops when the node reads live.
        if (placement == Placement.Unproved)
        {
            return (new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = node.Uid, ParentId = node.ParentUid }, null);
        }

        if (node.IsTrashed || change.IsTrashed || trashedBetween)
        {
            return (new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = node.Uid, ParentId = node.ParentUid, Name = node.LocalName, Path = path, Attributes = attributes }, null);
        }

        // A name that cannot be decrypted, or whose signature or keys did not verify, is not delivered as a change; the
        // root is read whole instead, and that listing refuses the object, so the engine keeps what it knew of it.
        if (node.Name is null || path is null || node.Authorship == Authorship.Failed)
        {
            if (handOver)
            {
                return (null, null);
            }

            WholeReads.Delivered(DateTimeOffset.UtcNow, WholeReadCause.UnreadableName);
            return (new EventLogEntry<string>(EventLogChangeType.Skipped), null);
        }

        return (new EventLogEntry<string>(EventLogChangeType.ChangedOrMoved)
        {
            Id = node.Uid,
            ParentId = node.ParentUid,
            Name = node.LocalName,
            Path = path,
            RevisionId = node.Revision?.Uid,
            Attributes = attributes,
            Size = node.IsFolder ? null : node.Revision?.ClaimedSize,

            // The stored size stands in for a size the uploader did not claim, as it does in a listing.
            SizeOnStorage = node.IsFolder ? null : node.Revision?.StorageSize ?? 0,
        }, null);
    }

    /// <summary>Where a node stands, as its parents prove it.</summary>
    private enum Placement
    {
        /// <summary>Its parents lead to the root.</summary>
        Inside,

        /// <summary>Its parents lead to a top folder that is not the root.</summary>
        Outside,

        /// <summary>Its parents cannot be followed: one Proton reports does not exist, a loop, or a chain past the deepest read.</summary>
        Unproved,
    }

    /// <summary>
    /// Where the node stands, its path relative to the root when it is inside and every name on the way decrypts, and
    /// whether a folder between it and the root is in Trash. Ancestors read once are reused for the rest of the reading,
    /// and folders the root holds as recently read live are taken as read.
    /// </summary>
    private async Task<(Placement Placement, string? Path, bool TrashedBetween)> PlaceAsync(DriveNode node, Dictionary<string, DriveNode?> ancestors, CancellationToken cancellationToken)
    {
        var names = new List<string?> { node.LocalName };
        var seen = new HashSet<string>(StringComparer.Ordinal) { node.Uid };
        var trashedBetween = false;
        var current = node;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (current.ParentUid is not { } parentUid)
            {
                return (Placement.Outside, null, false);
            }

            if (!seen.Add(parentUid))
            {
                return (Placement.Unproved, null, false);
            }

            if (parentUid == rootUid)
            {
                names.Reverse();
                return (Placement.Inside, names.Contains(null) ? null : string.Join('/', names), trashedBetween);
            }

            if (!ancestors.TryGetValue(parentUid, out var parent))
            {
                parent = placements is null
                    ? await drive.GetAsync(parentUid, cancellationToken).ConfigureAwait(false)
                    : await placements.FolderAsync(drive, parentUid, cancellationToken).ConfigureAwait(false);
                ancestors[parentUid] = parent;
            }

            // Only a folder can place what lies beneath it, and only the folder asked for.
            if (parent is null || !parent.IsFolder || parent.Uid != parentUid)
            {
                return (Placement.Unproved, null, false);
            }

            // A name whose signature did not verify gives no path, so the root is read whole rather than an exclusion or a
            // move being decided from it.
            trashedBetween |= parent.IsTrashed;
            names.Add(parent.Authorship == Authorship.Failed ? null : parent.Name);
            current = parent;
        }

        return (Placement.Unproved, null, false);
    }

    /// <summary>
    /// Delivers the differences handed over: read together by identity a batch at a time, with every node the batch left
    /// out read alone, each turned into the entry a feed change about the node gives, and delivered in batches of at most
    /// <see cref="BatchSize"/> whose processed callback records nothing. A difference that gives no entry, as one whose
    /// name cannot be read, is dropped. Whatever a failed read or a stop leaves undelivered waits for the next reading.
    /// </summary>
    private async Task HandOverAsync(CancellationToken cancellationToken)
    {
        List<VerifierCandidate> waiting;
        lock (_handOverGate)
        {
            waiting = [.. _handOver];
            _handOver.Clear();
        }

        var delivered = 0;
        try
        {
            var ancestors = new Dictionary<string, DriveNode?>(StringComparer.Ordinal);
            foreach (var batch in waiting.Chunk(BatchSize))
            {
                var nodes = await drive.ReadManyAsync([.. batch.Select(difference => difference.Id)], cancellationToken).ConfigureAwait(false);
                var entries = new List<EventLogEntry<string>>(batch.Length);
                foreach (var difference in batch)
                {
                    var change = new DriveChange(string.Empty, DriveChangeKind.NodeUpdated, difference.Id, difference.Parent);
                    var (entry, _) = await EntryForAsync(change, nodes.GetValueOrDefault(difference.Id), ancestors, cancellationToken, handOver: true).ConfigureAwait(false);
                    if (entry is not null)
                    {
                        entries.Add(entry);
                    }
                }

                if (entries.Count > 0)
                {
                    LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(entries, static () => { }) { VolumeId = volumeId, Scope = string.Empty });
                }

                delivered += batch.Length;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // What could not be read waits for the next reading; the feed itself was read, so no problem is reported.
        }
        finally
        {
            if (delivered < waiting.Count)
            {
                HandOver([.. waiting.Skip(delivered)]);
            }
        }
    }

    private void Deliver(IPropertyRepository onScheduler, IReadOnlyCollection<EventLogEntry<string>> entries, string cursor)
    {
        _wholeReadDelivered |= entries.Any(entry => entry.ChangeType == EventLogChangeType.Skipped);
        _delivered = cursor;
        LogEntriesReceived?.Invoke(
            this,
            new EventLogEntriesReceivedEventArgs<string>(entries, () =>
            {
                onScheduler.Set(CursorKey, cursor);
                if (entries.Any(entry => entry.ChangeType == EventLogChangeType.Skipped))
                {
                    onScheduler.Set(WholeReadKey, string.Empty);
                }
            }) { VolumeId = volumeId, Scope = string.Empty });
    }
}
