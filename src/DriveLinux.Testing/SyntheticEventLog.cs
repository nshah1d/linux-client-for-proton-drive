using System.Collections.Concurrent;
using DriveLinux.Sync;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DriveLinux.Testing;

/// <summary>
/// Event log whose entries are queued explicitly by the scenario and delivered when the adapter asks for events,
/// so delivery order relative to update detection is deterministic. Each acknowledgement is recorded as a count in the
/// engine's property store, as a real source records its cursor there.
/// </summary>
public sealed class SyntheticEventLog<TId>(int volumeId) : IEventLogClient<TId>, IEngineCursorSource, IEventSourceStatus, IRemoteWholeRead, IRemoteHandOver
{
    /// <summary>The most entries in one hand-over batch, the real source's batch size.</summary>
    private const int HandOverBatchSize = 100;

    private readonly Lock _handOverGate = new();
    private readonly List<VerifierCandidate> _handOver = [];

    // The problem this source's own cursor read raised, the only one a later read clears.
    private string? _storeProblem;

    /// <summary>
    /// Gets or sets how a difference handed over becomes the entry a feed change about its node gives, which the scenario
    /// builds from its tree as the real source reads Proton; null for one that gives no entry. With none set, differences
    /// wait.
    /// </summary>
    public Func<VerifierCandidate, EventLogEntry<TId>?>? Resolve { get; set; }

    /// <summary>Gets how many hand-over batches were delivered.</summary>
    public int HandOverBatches { get; private set; }

    /// <summary>Gets or sets whether a hand-over throws without taking the differences, as a source whose store fails would.</summary>
    public bool RefusesHandOver { get; set; }

    public void HandOver(IReadOnlyCollection<VerifierCandidate> differences)
    {
        if (RefusesHandOver)
        {
            throw new InvalidOperationException("The source refused the hand-over");
        }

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

    /// <summary>The property under which the count of acknowledged batches is recorded.</summary>
    public const string CursorKey = "DriveLinux.SyntheticEventCursor";

    /// <summary>The batches waiting, each marked when it is the one whole read the requests waiting asked for.</summary>
    private readonly ConcurrentQueue<(IReadOnlyCollection<EventLogEntry<TId>> Batch, bool Requested)> _pending = new();
    private bool _enabled;
    private int _requestQueued;

    public event EventHandler<EventLogEntriesReceivedEventArgs<TId>>? LogEntriesReceived;

    /// <summary>Gets the number of batches the adapter has acknowledged as processed.</summary>
    public int AcknowledgedBatches { get; private set; }

    /// <summary>Gets the engine property store the driver gave this source for use outside the engine's units.</summary>
    public IPropertyRepository? CursorStore { get; private set; }

    /// <summary>Gets the same store for the processed callback, which the engine runs inside a unit of the store's scheduler.</summary>
    public IPropertyRepository? CursorStoreOnScheduler { get; private set; }

    /// <summary>Gets or sets the reason remote changes are not being read, standing in for a source that cannot reach them.</summary>
    public string? Problem { get; set; }

    public void UseCursorStore(IPropertyRepository properties, IPropertyRepository onScheduler)
    {
        CursorStore = properties;
        CursorStoreOnScheduler = onScheduler;
    }

    public void Enable() => _enabled = true;

    public void Disable() => _enabled = false;

    public void Push(params EventLogEntry<TId>[] entries) => _pending.Enqueue((entries, false));

    /// <summary>Gets the batches reported but not yet read by the client, which wait here as Proton's changes wait under a cursor.</summary>
    public int PendingBatches => _pending.Count;

    /// <summary>Queues the entry a feed sends when it lost changes: every root in the scope must be read whole.</summary>
    public void PushSkipped() => Push(new EventLogEntry<TId>(EventLogChangeType.Skipped));

    /// <summary>Gets how many whole reads were requested.</summary>
    public int WholeReadsRequested { get; private set; }

    /// <summary>Gets how many whole reads were delivered, those asked for and those the scenario pushed alike.</summary>
    public int WholeReadsDelivered { get; private set; }

    public WholeReads WholeReads { get; private set; } = new();

    /// <summary>
    /// Loses what a real source holds in memory alone, as its process ending does: the differences waiting to be handed
    /// over, and the record of whole reads with the walk a joined request left due. The batches waiting stay, as Proton
    /// keeps its changes under the cursor.
    /// </summary>
    public void LoseMemory()
    {
        lock (_handOverGate)
        {
            _handOver.Clear();
        }

        WholeReads = new WholeReads();
    }

    /// <summary>
    /// Records the request and, unless it joined a read under way or one is already queued, queues one whole read behind
    /// the batches already waiting, as a real source asks for one at its next reading.
    /// </summary>
    public void RequestWholeRead(WholeReadCause cause)
    {
        WholeReadsRequested++;
        if (WholeReads.Request(cause) && Interlocked.Exchange(ref _requestQueued, 1) == 0)
        {
            _pending.Enqueue(([new EventLogEntry<TId>(EventLogChangeType.Skipped)], true));
        }
    }

    /// <summary>
    /// Gets or sets an action run once, the next time the adapter asks for events and before anything is delivered, so a
    /// scenario can act at the moment the adapter reads this log.
    /// </summary>
    public Action? BeforeNextRead { get; set; }

    public Task GetEventsAsync()
    {
        // The source's own read of its cursor, on the route a real source takes at every read of events, and a store that
        // refuses it becomes the source's problem, as it does there; a later read that succeeds clears that problem, as a
        // real source's next good read does, and leaves alone one a scenario set.
        try
        {
            _ = CursorStore?.Get<int>(CursorKey);
            if (_storeProblem is not null && Problem == _storeProblem)
            {
                Problem = null;
            }

            _storeProblem = null;
        }
        catch (Proton.Drive.Shared.FaultyStateException exception)
        {
            Problem = _storeProblem = $"Proton's changes could not be read: {exception.Message}";
        }

        if (_enabled && BeforeNextRead is { } action)
        {
            BeforeNextRead = null;
            action();
        }

        var wholeRead = false;
        while (_enabled && _pending.TryDequeue(out var waiting))
        {
            var (batch, requested) = waiting;
            if (requested)
            {
                Volatile.Write(ref _requestQueued, 0);
            }

            if (batch.Any(entry => entry.ChangeType == EventLogChangeType.Skipped))
            {
                wholeRead = true;
                WholeReadsDelivered++;
                WholeReads.Delivered(DateTimeOffset.UtcNow, requested ? null : WholeReadCause.ContinuityLost);
            }

            LogEntriesReceived?.Invoke(
                this,
                new EventLogEntriesReceivedEventArgs<TId>(batch, Acknowledge) { VolumeId = volumeId, Scope = string.Empty });
        }

        // As the real source does, differences go only after the feed, never while it has a problem or beside a whole read.
        if (_enabled && Problem is null && !wholeRead && Resolve is { } resolve)
        {
            List<VerifierCandidate> handed;
            lock (_handOverGate)
            {
                handed = [.. _handOver];
                _handOver.Clear();
            }

            foreach (var batch in handed.Chunk(HandOverBatchSize))
            {
                var entries = batch.Select(resolve).OfType<EventLogEntry<TId>>().ToArray();
                if (entries.Length > 0)
                {
                    HandOverBatches++;
                    LogEntriesReceived?.Invoke(
                        this,
                        new EventLogEntriesReceivedEventArgs<TId>(entries, static () => { }) { VolumeId = volumeId, Scope = string.Empty });
                }
            }
        }

        return Task.CompletedTask;
    }

    private void Acknowledge()
    {
        AcknowledgedBatches++;
        CursorStoreOnScheduler?.Set(CursorKey, AcknowledgedBatches);
    }
}
