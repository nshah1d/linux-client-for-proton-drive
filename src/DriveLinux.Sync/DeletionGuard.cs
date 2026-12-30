using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>
/// Stands between the remote event source and the engine so that a confirmed web deletion keeps its path deleted while
/// any unique local bytes it reaches are kept in recovery for an explicit decision.
/// </summary>
/// <remarks>
/// <para>
/// The engine resolves an edit racing a deletion by restoring the edited side, which would undo the web deletion. The
/// guard prevents that conflict from ever reaching it: before a batch holding deletions is passed on, each deletion is
/// confirmed through the remote, every local file beneath the deleted path whose SHA-1 differs from the copy Proton
/// holds, or that has no such copy, is moved into the root's recovery area with a conflict record, and a local re-read is
/// requested. The batch then reaches the engine in the same detection, and the local re-read follows it in the same pass,
/// so the engine meets a deletion on both sides, which it settles with nothing to restore.
/// </para>
/// <para>
/// Proton refuses to list a folder in Trash, so the copies beneath a deleted folder are found by identity: each local file
/// is paired with the remote node the engine synchronised it with, and those nodes are read from Proton in one batch. The
/// pairing lives in the engine's databases, which are read only while no pass runs, so a folder deletion first holds its
/// batch, the driver records the pairing between passes through <see cref="Pair"/>, and the batch is guarded on the next
/// pass. A local file the engine never paired, such as one created since, has no copy and is kept in recovery.
/// </para>
/// <para>
/// A file deletion is paired the same way, because the file now at the deleted node's path need not be that node's copy:
/// it may be a file never synchronised, or another node's. Only the local file the engine pairs with the deleted node is
/// guarded, so a file that merely shares the path stays where it is and no conflict names the node's bytes as its own.
/// One local file the engine has paired with no node also counts as the node's copy: the file now at the path when the
/// engine pairs the node with a different local object, as a save through a rename the engine has not yet read leaves it.
/// </para>
/// <para>
/// Each file let retire is recorded with the identity and digest of the copy Proton holds, so its recovery entry can
/// later be reclaimed on proof that the copy is still in Trash with those bytes.
/// </para>
/// <para>
/// Proton's feed reports every node this client moved to Trash itself as a deletion carrying the path the node had, and
/// by then that path may hold a file written since: a save through a temporary file and a rename leaves a new object
/// where the old one was, and the engine may have removed the old one's copy rather than edit it. Such a removal was
/// decided from the local side and recorded before it was sent, so a deletion of a node with an active record reaches
/// nothing local, whatever its path now holds.
/// </para>
/// <para>
/// A deletion that cannot be confirmed holds its batch and every later one back, so nothing is removed locally on the
/// strength of an event that may only mean lost access. A deletion that carries only the node's identity, as one for a
/// node that can no longer be read does, is confirmed the same way before its batch passes, and is dropped from the batch
/// when the node reads live, as it does once a withdrawn share returns. A copy whose digest Proton
/// does not hold verified counts as no copy, so the local file is kept and the outcome is a decision rather than a loss.
/// A stop ends the remote reads and leaves the batch held.
/// </para>
/// </remarks>
public sealed class DeletionGuard : IEventLogClient<string>, ICancellableEventSource
{
    public const string ConflictKind = "web-deletion";

    private readonly IEventLogClient<string> _inner;
    private readonly IRemoteInspector _inspector;
    private readonly LinuxFileSystemClient _local;
    private readonly Action _requestLocalRescan;
    private readonly OperationJournal _journal;
    private readonly int _rootId;
    private readonly string _epoch;
    private readonly TimeProvider _time;
    private readonly List<EventLogEntriesReceivedEventArgs<string>> _received = [];
    private readonly Queue<EventLogEntriesReceivedEventArgs<string>> _held = new();
    private readonly Dictionary<string, (string Path, bool IsDirectory)> _awaitingPairing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyDictionary<long, string>> _pairings = new(StringComparer.Ordinal);
    private readonly HashSet<string> _liveDespiteDeletion = new(StringComparer.Ordinal);
    private CancellationToken _cancellation;

    public DeletionGuard(
        IEventLogClient<string> inner,
        IRemoteInspector inspector,
        LinuxFileSystemClient local,
        Action requestLocalRescan,
        OperationJournal journal,
        int rootId,
        string epoch,
        TimeProvider time)
    {
        _inner = inner;
        _inspector = inspector;
        _local = local;
        _requestLocalRescan = requestLocalRescan;
        _journal = journal;
        _rootId = rootId;
        _epoch = epoch;
        _time = time;
        _inner.LogEntriesReceived += (_, batch) => _received.Add(batch);
    }

    public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

    /// <summary>Raised after unique bytes are preserved and before the batch reaches the engine.</summary>
    internal event Action? Preserved;

    /// <summary>Gets the number of batches waiting because a deletion in them could not be confirmed or its bytes kept.</summary>
    public int HeldBatches => _held.Count;

    /// <summary>Gets the files whose unique bytes could not be kept for lack of recovery space, holding their batch.</summary>
    public IReadOnlyList<ItemFailure> Waiting { get; private set; } = [];

    /// <summary>Gets whether a held deletion waits for the engine's pairing of the local files it reaches.</summary>
    public bool AwaitsPairing => _awaitingPairing.Count > 0;

    /// <summary>
    /// Records, for each deletion waiting on it, the remote identity the engine synchronised each local file at or beneath
    /// the deleted path with. For a file deletion, a file the engine has paired with no node counts as the deleted node's
    /// copy when the engine pairs that node with a different local object, as a save through a rename leaves it. The pairing is read
    /// from the engine's databases, so this is called only while no pass runs.
    /// </summary>
    /// <param name="remoteIdentityOfLocal">The remote identity the engine pairs a local identity with, or null.</param>
    /// <param name="localIdentityOfRemote">The local identity the engine pairs a remote identity with, or null.</param>
    public void Pair(Func<long, string?> remoteIdentityOfLocal, Func<string, long?> localIdentityOfRemote)
    {
        foreach (var (nodeId, (path, isDirectory)) in _awaitingPairing)
        {
            var pairs = new Dictionary<long, string>();
            var nodesCopy = isDirectory ? null : localIdentityOfRemote(nodeId);
            foreach (var file in _local.DescribeFiles(path))
            {
                // Which of its two identities the engine holds a file under depends on how many names the file had when it was
                // last described, which may be more or fewer than it has now. The pairing is kept under the file's own,
                // which neither a link nor a rename made before the pairing is used can change.
                if ((remoteIdentityOfLocal(file.NameId) ?? remoteIdentityOfLocal(file.ObjectId)) is { } remoteId)
                {
                    pairs[file.ObjectId] = remoteId;
                }
                else if (nodesCopy is { } copy && copy != file.ObjectId)
                {
                    pairs[file.ObjectId] = nodeId;
                }
            }

            _pairings[nodeId] = pairs;
        }

        _awaitingPairing.Clear();
    }

    public void Enable() => _inner.Enable();

    public void Disable() => _inner.Disable();

    public void UseCancellation(CancellationToken cancellationToken) => _cancellation = cancellationToken;

    /// <summary>
    /// Passes on every batch whose deletions are confirmed, in order. A held batch keeps every later one behind it, so the
    /// feed is read only once nothing is held: what Proton reports while a batch is held waits at Proton, behind the feed's
    /// cursor, however long the hold lasts. One reading holds everything since the cursor in memory until it has been
    /// guarded, which follows how far behind the feed is rather than how large the root is.
    /// </summary>
    public async Task GetEventsAsync()
    {
        Waiting = [];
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
            // The batch being guarded stays held. Bytes it preserved before the stop have left their paths, so a local
            // re-read is requested, as one is after any preservation.
            _requestLocalRescan();
        }
    }

    /// <summary>Passes on held batches in order until one cannot pass; true when none is left held.</summary>
    private async Task<bool> PassHeldAsync(CancellationToken cancellationToken)
    {
        while (_held.TryPeek(out var batch))
        {
            if (!await GuardAsync(batch, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            _held.Dequeue();
            foreach (var entry in batch.Entries.Where(IsDeletion))
            {
                _pairings.Remove(entry.Id!);
            }

            LogEntriesReceived?.Invoke(this, WithoutStaleDeletions(batch));
        }

        return true;
    }

    /// <summary>The batch without the deletions by identity alone whose nodes read live, or the batch itself when it holds none.</summary>
    private EventLogEntriesReceivedEventArgs<string> WithoutStaleDeletions(EventLogEntriesReceivedEventArgs<string> batch)
    {
        if (_liveDespiteDeletion.Count == 0)
        {
            return batch;
        }

        var kept = batch.Entries.Where(entry => !(IsDeletionByIdentityOnly(entry) && _liveDespiteDeletion.Contains(entry.Id!))).ToList();
        _liveDespiteDeletion.Clear();
        return new EventLogEntriesReceivedEventArgs<string>(kept, batch.ConsiderEventsProcessed) { VolumeId = batch.VolumeId, Scope = batch.Scope };
    }

    // Only a plain deletion is confirmed: a node moved out of view was read live where it now is, and confirming it again
    // would cost a read of its whole ancestry for every change in the volume outside the root.
    private static bool IsDeletionByIdentityOnly(EventLogEntry<string> entry) =>
        entry.ChangeType == EventLogChangeType.Deleted && !string.IsNullOrEmpty(entry.Id) && string.IsNullOrEmpty(entry.Path);

    private static bool IsDeletion(EventLogEntry<string> entry) =>
        entry.ChangeType is EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom && !string.IsNullOrEmpty(entry.Id) && !string.IsNullOrEmpty(entry.Path);

    /// <summary>
    /// Preserves unique local bytes for each confirmed deletion in a batch; false when one, by path or by identity alone,
    /// cannot be confirmed, when any deletion in it still needs the engine's pairing, or when the copies Proton holds
    /// cannot be read.
    /// </summary>
    private async Task<bool> GuardAsync(EventLogEntriesReceivedEventArgs<string> batch, CancellationToken cancellationToken)
    {
        _liveDespiteDeletion.Clear();

        // The deletions by identity alone are read in one call, which proves the root readable once for all of them: read
        // one at a time, every node Proton reports gone proves the root again, a listing and a walk of its ancestry each,
        // and a Trash emptied for good reports thousands of them at once.
        var byIdentity = batch.Entries.Where(IsDeletionByIdentityOnly).Select(entry => entry.Id!).Distinct(StringComparer.Ordinal).ToList();
        var looked = byIdentity.Count == 0
            ? new Dictionary<string, RemoteLookup>(StringComparer.Ordinal)
            : await _inspector.LookupManyAsync(byIdentity, cancellationToken).ConfigureAwait(false);
        foreach (var id in byIdentity)
        {
            var kind = looked.TryGetValue(id, out var lookup) ? lookup.Kind : RemoteLookupKind.Unreadable;
            if (kind == RemoteLookupKind.Unreadable)
            {
                return false;
            }

            if (kind == RemoteLookupKind.Live)
            {
                _liveDespiteDeletion.Add(id);
            }
        }

        // Every confirmed deletion still to be paired is named before any is acted on, so the one pairing made between passes
        // settles the whole batch. Named one at a time, each would wait a pass of its own and read every deletion before it
        // again. A node that reads live is not named: pairing walks the folder at its path, and a move costs no such walk.
        foreach (var entry in batch.Entries.Where(IsDeletion))
        {
            if (_pairings.ContainsKey(entry.Id!) || !_local.Holds(entry.Path!) || _journal.Suppressions.IsActive(_rootId, _epoch, entry.Id!))
            {
                continue;
            }

            var read = await _inspector.GetNodeAsync(entry.Id!, cancellationToken).ConfigureAwait(false);
            if (read.Kind == RemoteLookupKind.Unreadable)
            {
                return false;
            }

            if (read.Kind != RemoteLookupKind.Live)
            {
                _awaitingPairing[entry.Id!] = (entry.Path!, entry.Attributes.HasFlag(FileAttributes.Directory));
            }
        }

        if (_awaitingPairing.Count > 0)
        {
            return false;
        }

        var preserved = false;
        foreach (var entry in batch.Entries.Where(IsDeletion))
        {
            // A deletion that reaches nothing on the local side has no bytes to keep and removes nothing here, confirmed
            // or not, so it is not read from the remote: the client's own removals come back through the change feed
            // this way, and each read is a request for the node and one for every folder above it.
            if (!_local.Holds(entry.Path!) || _journal.Suppressions.IsActive(_rootId, _epoch, entry.Id!))
            {
                continue;
            }

            var lookup = await _inspector.GetNodeAsync(entry.Id!, cancellationToken).ConfigureAwait(false);
            if (lookup.Kind == RemoteLookupKind.Unreadable)
            {
                return false;
            }

            if (lookup.Kind == RemoteLookupKind.Live)
            {
                // Still in the namespace, so the event records a move out of view rather than a deletion.
                continue;
            }

            var path = entry.Path!;
            var localFiles = _local.DescribeFiles(path);
            if (localFiles.Count == 0)
            {
                continue;
            }

            var isDirectory = entry.Attributes.HasFlag(FileAttributes.Directory);
            if (!_pairings.TryGetValue(entry.Id!, out var pairs))
            {
                _awaitingPairing[entry.Id!] = (path, isDirectory);
                if (preserved)
                {
                    _requestLocalRescan();
                }

                return false;
            }

            Func<LocalFileState, RemoteNode?> copyOf;
            Func<LocalFileState, bool> reached;
            if (isDirectory)
            {
                IReadOnlyDictionary<string, RemoteNode> held;
                try
                {
                    held = await _inspector.NodesAsync([.. pairs.Values.Distinct(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (preserved)
                    {
                        _requestLocalRescan();
                    }

                    return false;
                }

                copyOf = file => pairs.TryGetValue(file.ObjectId, out var remoteId) && held.TryGetValue(remoteId, out var node) && !node.IsDirectory ? node : null;
                reached = _ => true;
            }
            else
            {
                // Only the deleted node's own local copy is reached: the engine removes nothing else for this deletion.
                copyOf = _ => lookup.Node;
                reached = file => pairs.TryGetValue(file.ObjectId, out var remoteId) && remoteId == entry.Id;
            }

            foreach (var file in localFiles.Where(reached))
            {
                var remote = copyOf(file);
                var unique = remote?.ClaimedSha1 is not { } claimed || !claimed.Span.SequenceEqual(file.Sha1.Span);
                if (!unique)
                {
                    // The copy Proton holds is what lets the file's recovery entry be reclaimed once the engine retires it.
                    var digest = Convert.ToHexStringLower(file.Sha1.Span);
                    _journal.Retirements.Record(_rootId, file.ObjectId, digest, remote!.Id, digest, _time.GetUtcNow());
                    continue;
                }

                string? recoveryPath;
                try
                {
                    recoveryPath = _local.Preserve(file.RelativePath, RecoveryReason.UniqueBytesBeforeWebDeletion);
                }
                catch (FileSystemClientException<long> exception) when (exception.ErrorCode == FileSystemErrorCode.FreeSpaceExceeded)
                {
                    // The bytes cannot be kept, so the deletion waits rather than reaching them; what was kept stays kept.
                    Waiting = [new ItemFailure(file.RelativePath, "Local", exception.ErrorCode, exception.Message)];
                    if (preserved)
                    {
                        _requestLocalRescan();
                    }

                    return false;
                }

                if (recoveryPath is not null)
                {
                    var facts = new ConflictFacts(
                        ConflictKind,
                        file.RelativePath,
                        recoveryPath,
                        remote?.Id ?? entry.Id!,
                        file.ObjectId,
                        Convert.ToHexStringLower(file.Sha1.Span),
                        remote?.ClaimedSha1 is { } claimedSha1 ? Convert.ToHexStringLower(claimedSha1.Span) : null,
                        [ConflictActions.Restore, ConflictActions.Export, ConflictActions.Discard]);
                    _journal.Conflicts.Record(_rootId, facts, _time.GetUtcNow());
                    preserved = true;
                }
            }
        }

        if (preserved)
        {
            Preserved?.Invoke();
            _requestLocalRescan();
        }

        return true;
    }
}
