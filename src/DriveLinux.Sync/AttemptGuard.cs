using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;

namespace DriveLinux.Sync;

/// <summary>
/// The remote client as the engine sees it, with every create, revision and folder create journalled before it is sent
/// and its outcome recorded, so a create whose answer was lost is never repeated blindly.
/// </summary>
/// <remarks>
/// <para>
/// Each file create and revision carries a fresh attempt identifier, which the remote adapter writes into the revision's
/// signed metadata. An attempt is uncertain when it fails with a timeout, a network, server, offline or unknown error,
/// a cancellation or any failure other than the contract's clean rejection, or when it was in flight as the service
/// stopped. While one is uncertain, the next request for the same target is resolved first: a node at that
/// name carrying one of the target's attempt identifiers, with the expected size and the SHA-1 the attempt sent, is
/// adopted as the result without sending the content again; a folder of that name is adopted under the engine's own rule that two same-named folders
/// are one; anything else proves the attempt never committed. A lookup that fails keeps the attempt uncertain and the
/// request refused, so an outcome is never assumed in either direction.
/// </para>
/// <para>
/// An uncertain create that did commit leaves a node the engine has not seen, which a listing would present as a second
/// object at the same name. Listings therefore leave out a node carrying an uncertain attempt's identifier until the
/// retried request adopts it, and the suppression filter drops remote events about it for the same reason. A folder
/// carries no attempt identifier, so a folder at an uncertain folder create's name is left out only while it is empty:
/// an empty folder there is the client's own unfinished work, which the retried create adopts by name, or which goes to
/// Trash with its parent if the parent is deleted locally first; a folder holding anything holds someone's content, and
/// the engine sees it and keeps that content as its own rules say.
/// </para>
/// <para>
/// The guard records a commit before the engine does. A crash between the two leaves a committed attempt whose result the
/// engine never recorded, which the restarted engine would meet as a name already taken. Every commit is therefore kept
/// with the node and revision it produced until the engine is seen to have recorded it, after every pass: a create once
/// the engine's tree holds its node at any revision, a revision once the tree holds it or a later write of this client
/// followed it, and either once this client has removed the node, which it could only do knowing it. At start, a commit
/// still not recorded is reopened as uncertain, so the engine's retry adopts it, and an uncertain create whose node the
/// engine does hold is settled as committed. A commit left unmarked because a later revision replaced it would otherwise
/// be reopened at every start and have its folder listed before the root is served.
/// </para>
/// <para>
/// A settlement the journal cannot write is kept in memory and written before anything else is sent; until it is, every
/// create, revision and folder create is refused with the contract's local storage error, which the engine retries.
/// </para>
/// </remarks>
public sealed class AttemptGuard(IFileSystemClient<string> origin, IRemoteInspector inspector, OperationJournal journal, int rootId, TimeProvider time)
    : FileSystemClientDecoratorBase<string>(origin)
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<PendingSettlement> _pending = new();

    /// <summary>
    /// Held while settlements are written. A flush peeks, writes and only then dequeues, so two at once could both write
    /// the first and the second dequeue the next one, which nobody wrote, while four transfers settle side by side.
    /// </summary>
    private readonly Lock _flushing = new();

    public override async Task<IDestinationRevision<string>> CreateFileAsync(
        NodeInfo<string> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        var parent = info.ParentId ?? throw new ArgumentException("A new file needs its parent.", nameof(info));
        FlushPending();
        var adopted = await ResolveByNameAsync(AttemptKind.CreateFile, parent, info.Name, info.Size, cancellationToken).ConfigureAwait(false);
        if (adopted is not null)
        {
            return new AdoptedRevision(info, adopted);
        }

        var attemptId = Begin(AttemptKind.CreateFile, parent, info.Name);
        using (inspector.BeginAttempt(attemptId))
        {
            try
            {
                var revision = await base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
                return new TrackedRevision(revision, this, attemptId);
            }
            catch (Exception exception) when (exception is not FileSystemClientException { ErrorCode: FileSystemErrorCode.LocalStorageError })
            {
                Record(attemptId, Classify(exception));
                throw;
            }
        }
    }

    public override async Task<IDestinationRevision<string>> CreateRevisionAsync(
        NodeInfo<string> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        var nodeId = info.Id ?? throw new ArgumentException("A revision needs its file.", nameof(info));
        FlushPending();
        var uncertain = journal.Attempts.Uncertain(rootId, nodeId, string.Empty);
        if (uncertain.Count > 0)
        {
            var lookup = await inspector.GetNodeAsync(nodeId, cancellationToken).ConfigureAwait(false);
            if (lookup.Kind == RemoteLookupKind.Unreadable)
            {
                throw Unproved(nodeId);
            }

            var ours = lookup is { Kind: RemoteLookupKind.Live, Node: { } node }
                && uncertain.Any(attempt => attempt.AttemptId == node.AttemptId && SentThisContent(attempt.AttemptId, node))
                && node.Size == size;
            var adoptedInfo = ours ? await GetInfoAsync(info.Copy(), cancellationToken).ConfigureAwait(false) : null;
            foreach (var attempt in uncertain)
            {
                var adopting = ours && attempt.AttemptId == lookup.Node!.AttemptId;
                Record(attempt.AttemptId, adopting ? AttemptState.Adopted : AttemptState.NotCommitted, adopting ? adoptedInfo : null);
            }

            if (adoptedInfo is not null)
            {
                return new AdoptedRevision(info, adoptedInfo);
            }
        }

        var attemptId = Begin(AttemptKind.CreateRevision, nodeId, string.Empty);
        using (inspector.BeginAttempt(attemptId))
        {
            try
            {
                var revision = await base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
                return new TrackedRevision(revision, this, attemptId);
            }
            catch (Exception exception) when (exception is not FileSystemClientException { ErrorCode: FileSystemErrorCode.LocalStorageError })
            {
                Record(attemptId, Classify(exception));
                throw;
            }
        }
    }

    public override async Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        var parent = info.ParentId ?? throw new ArgumentException("A new folder needs its parent.", nameof(info));
        FlushPending();
        var adopted = await ResolveByNameAsync(AttemptKind.CreateFolder, parent, info.Name, expectedSize: -1, cancellationToken).ConfigureAwait(false);
        if (adopted is not null)
        {
            return adopted;
        }

        var attemptId = Begin(AttemptKind.CreateFolder, parent, info.Name);
        try
        {
            var created = await base.CreateDirectoryAsync(info, cancellationToken).ConfigureAwait(false);
            Record(attemptId, AttemptState.Committed, created);
            return created;
        }
        catch (Exception exception)
        {
            Record(attemptId, Classify(exception));
            throw;
        }
    }

    public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(
        NodeInfo<string> info,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var uncertainHere = info.Id is { } directory
            ? journal.Attempts.UncertainForRoot(rootId).Where(attempt => attempt.Kind is AttemptKind.CreateFile or AttemptKind.CreateFolder && attempt.Target == directory).ToArray()
            : [];
        await foreach (var child in base.EnumerateAsync(info, cancellationToken).ConfigureAwait(false))
        {
            if (uncertainHere.Length > 0 && child.Id is { } childId && uncertainHere.Any(attempt => attempt.Name == child.Name))
            {
                if (child.IsDirectory())
                {
                    if (uncertainHere.Any(attempt => attempt.Kind == AttemptKind.CreateFolder && attempt.Name == child.Name)
                        && await IsEmptyFolderAsync(inspector, childId, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                }
                else
                {
                    var lookup = await inspector.GetNodeAsync(childId, cancellationToken).ConfigureAwait(false);
                    if (lookup.Node?.AttemptId is { } attemptId && uncertainHere.Any(attempt => attempt.AttemptId == attemptId))
                    {
                        continue;
                    }
                }
            }

            yield return child;
        }
    }

    /// <summary>Whether a remote folder is live and holds nothing; a folder that cannot be read counts as not empty, so it is shown.</summary>
    internal static async Task<bool> IsEmptyFolderAsync(IRemoteInspector inspector, string folderId, CancellationToken cancellationToken) =>
        await inspector.ChildrenByNameAsync(folderId, cancellationToken).ConfigureAwait(false) is { Kind: RemoteLookupKind.Live, Children.Count: 0 };

    /// <summary>
    /// Settles uncertain attempts the engine is no longer retrying, for example because it resolved the name another way.
    /// One whose target holds no node carrying its identifier never committed. One whose node is there waits for the
    /// engine's retry to adopt it while the engine may still retry; once <paramref name="engineSettled"/> says the engine
    /// holds no failing item, nothing will retry it, as when its local file was deleted or moved first, so a file create's
    /// node is settled as committed and shown to the engine like any other remote file. A failed read leaves the attempt
    /// uncertain.
    /// </summary>
    /// <param name="engineSettled">Whether the engine's latest run settled with no item failing, so no create is waiting to be retried.</param>
    /// <param name="cancellationToken">Ends the reads of Proton that look for each attempt's node.</param>
    /// <returns>
    /// The created nodes released to the engine's view, each under its create's target folder, which the engine meets only
    /// once they are handed to it or the root is read whole.
    /// </returns>
    public async Task<IReadOnlyList<VerifierCandidate>> SettleAbandonedAsync(bool engineSettled, CancellationToken cancellationToken)
    {
        var released = new List<VerifierCandidate>();
        var folders = new Dictionary<string, RemoteFolderListing>(StringComparer.Ordinal);
        var uncertain = journal.Attempts.UncertainForRoot(rootId);

        // Every revision's file is read in one call, each folder above them once, as creates are settled from one listing
        // of their folder: a churn can leave a revision uncertain for each of many files, and a read per file costs a
        // request for it and one for every folder above it, on every pass that settles.
        var files = uncertain.Where(attempt => attempt.Kind == AttemptKind.CreateRevision).Select(attempt => attempt.Target).ToHashSet(StringComparer.Ordinal);
        var revised = files.Count == 0
            ? new Dictionary<string, RemoteLookup>(StringComparer.Ordinal)
            : await inspector.LookupManyAsync(files, cancellationToken).ConfigureAwait(false);
        foreach (var attempt in uncertain)
        {
            RemoteLookup lookup;
            if (attempt.Kind == AttemptKind.CreateRevision)
            {
                lookup = RemoteLookup.AnswerFor(revised, attempt.Target);
                if (lookup.ConfirmsDeletion)
                {
                    Record(attempt.AttemptId, AttemptState.Withdrawn);
                    continue;
                }
            }
            else
            {
                var (folder, child) = await ChildAsync(folders, attempt.Target, attempt.Name, cancellationToken).ConfigureAwait(false);
                if (folder is RemoteLookupKind.Trashed or RemoteLookupKind.Absent)
                {
                    Record(attempt.AttemptId, AttemptState.Withdrawn);
                    continue;
                }

                lookup = child;
            }

            if (lookup.Kind == RemoteLookupKind.Unreadable)
            {
                continue;
            }

            var carriesThisAttempt = lookup.Node?.AttemptId == attempt.AttemptId
                || (attempt.Kind == AttemptKind.CreateFolder && lookup.Node is { IsDirectory: true });
            if (!carriesThisAttempt)
            {
                Record(attempt.AttemptId, AttemptState.NotCommitted);
            }
            else if (engineSettled && attempt.Kind is AttemptKind.CreateFile or AttemptKind.CreateFolder)
            {
                // Released rather than removed: the node holds the content the file had, or is the folder the engine
                // made, and the engine meets it as a remote object, so nothing is deleted outside its guarded removals.
                journal.Attempts.SettleWithResult(attempt.AttemptId, AttemptState.Committed, lookup.Node!.Id, resultRevision: null);
                released.Add(new VerifierCandidate(lookup.Node.Id, attempt.Target, VerifierCandidateKind.OnProtonOnly));
            }
        }

        return released;
    }

    /// <summary>
    /// Before the engine runs: each commit the engine has not recorded is reopened as uncertain, so the engine's retry
    /// adopts it, and each uncertain create whose node the engine holds is settled as committed.
    /// </summary>
    /// <param name="engineHolds">Whether the engine's remote tree holds a node, and at which revision.</param>
    /// <param name="cancellationToken">Ends the reads of Proton that look for each uncertain create's node.</param>
    /// <param name="removedByClient">Whether this client has removed a node from the remote since it was written.</param>
    /// <param name="progress">Told how many uncertain creates there are and as each one's folder is read.</param>
    public async Task ReconcileAtStartAsync(
        Func<string, (bool Known, string? RevisionId)> engineHolds,
        CancellationToken cancellationToken,
        Func<string, bool>? removedByClient = null,
        Action<int, int>? progress = null)
    {
        var seen = new List<string>();
        var commits = journal.Attempts.CommitsNotSeenByEngine(rootId);
        var newest = commits.Count == 0 ? new Dictionary<string, string>() : journal.Attempts.NewestCommitOfEachNode(rootId);
        foreach (var commit in commits)
        {
            if (Recorded(commit, engineHolds, removedByClient, newest))
            {
                seen.Add(commit.Attempt.AttemptId);
            }
            else
            {
                journal.Attempts.Settle(commit.Attempt.AttemptId, AttemptState.Uncertain);
            }
        }

        journal.Attempts.MarkSeenByEngine(seen);
        var adopted = new List<string>();
        var folders = new Dictionary<string, RemoteFolderListing>(StringComparer.Ordinal);
        var creates = journal.Attempts.UncertainForRoot(rootId).Where(attempt => attempt.Kind is AttemptKind.CreateFile or AttemptKind.CreateFolder).ToList();
        var settled = 0;
        foreach (var attempt in creates)
        {
            progress?.Invoke(settled++, creates.Count);
            var (folder, lookup) = await ChildAsync(folders, attempt.Target, attempt.Name, cancellationToken).ConfigureAwait(false);
            if (folder is RemoteLookupKind.Trashed or RemoteLookupKind.Absent)
            {
                journal.Attempts.Settle(attempt.AttemptId, AttemptState.Withdrawn);
                continue;
            }

            var carriesThisAttempt = lookup is { Kind: RemoteLookupKind.Live, Node: { } node }
                && (node.AttemptId == attempt.AttemptId || (attempt.Kind == AttemptKind.CreateFolder && node.IsDirectory));
            if (carriesThisAttempt && engineHolds(lookup.Node!.Id).Known)
            {
                journal.Attempts.SettleWithResult(attempt.AttemptId, AttemptState.Committed, lookup.Node.Id, resultRevision: null);
                adopted.Add(attempt.AttemptId);
            }
        }

        journal.Attempts.MarkSeenByEngine(adopted);
    }

    /// <summary>
    /// What a folder is, and a name in it as one lookup by name would answer it, from a listing of the folder read once for
    /// every attempt made in it: each lookup by name lists the whole folder, so many attempts in a large folder would cost
    /// attempts times its size. A folder in Trash or gone answers its own kind, because an attempt made in it can no longer
    /// put anything in the root.
    /// </summary>
    private async Task<(RemoteLookupKind Folder, RemoteLookup Child)> ChildAsync(Dictionary<string, RemoteFolderListing> folders, string folder, string name, CancellationToken cancellationToken)
    {
        if (!folders.TryGetValue(folder, out var listing))
        {
            listing = folders[folder] = await inspector.ChildrenByNameAsync(folder, cancellationToken).ConfigureAwait(false);
        }

        if (listing is not { Kind: RemoteLookupKind.Live, Children: { } children })
        {
            return (listing.Kind, new RemoteLookup(RemoteLookupKind.Unreadable, null));
        }

        return (RemoteLookupKind.Live, children.TryGetValue(name, out var child) ? new RemoteLookup(RemoteLookupKind.Live, child) : new RemoteLookup(RemoteLookupKind.Absent, null));
    }

    /// <summary>
    /// The commits Proton answered with a node it does not hold, as items failing on the remote side, from the latest
    /// pass that settled.
    /// </summary>
    public IReadOnlyList<ItemFailure> Unconfirmed { get; private set; } = [];

    /// <summary>The nodes of the commits in <see cref="Unconfirmed"/>, each once, which the engine holds and Proton does not.</summary>
    public IReadOnlyList<string> UnconfirmedNodes { get; private set; } = [];

    /// <summary>
    /// After a pass: marks as seen every unmarked commit the engine has recorded. The nodes of those the engine still
    /// holds are read from Proton in one call and marked when Proton holds them, live or in Trash; those of nodes this
    /// client has since removed are marked without reading. Proton answering a commit with a node it does not hold is the
    /// one answer no later change explains, so such a commit stays unmarked, is listed in <see cref="Unconfirmed"/> with its
    /// node in <see cref="UnconfirmedNodes"/>, and true is returned so the engine is brought back to what Proton holds. A
    /// node that cannot be read is left for the next pass. Only recorded
    /// commits are read, so none is read twice.
    /// </summary>
    public async Task<bool> MarkSeenByEngineAsync(Func<string, (bool Known, string? RevisionId)> engineHolds, CancellationToken cancellationToken, Func<string, bool>? removedByClient = null)
    {
        var commits = journal.Attempts.CommitsNotSeenByEngine(rootId);
        var newest = commits.Count == 0 ? new Dictionary<string, string>() : journal.Attempts.NewestCommitOfEachNode(rootId);
        var recorded = commits.Where(commit => Recorded(commit, engineHolds, removedByClient, newest)).ToList();

        // A node this client removed is in Trash or gone for good, and Proton no longer holding it explains itself, so
        // its commits need no reading; only the nodes the engine still holds are confirmed against Proton.
        var removed = recorded.Where(commit => !engineHolds(commit.ResultId).Known).Select(commit => commit.Attempt.AttemptId).ToList();
        journal.Attempts.MarkSeenByEngine(removed);
        var held = recorded.Where(commit => engineHolds(commit.ResultId).Known).ToList();
        if (held.Count == 0)
        {
            Unconfirmed = [];
            UnconfirmedNodes = [];
            return false;
        }

        var looked = await inspector.LookupManyAsync([.. held.Select(commit => commit.ResultId).Distinct(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
        var seen = new List<string>();
        var unconfirmed = new List<ItemFailure>();
        var absent = new List<string>();
        foreach (var (attempt, resultId, _) in held)
        {
            switch (looked.GetValueOrDefault(resultId)?.Kind)
            {
                case RemoteLookupKind.Live or RemoteLookupKind.Trashed:
                    seen.Add(attempt.AttemptId);
                    break;
                case RemoteLookupKind.Absent:
                    unconfirmed.Add(new ItemFailure(attempt.Name, "Remote", FileSystemErrorCode.IntegrityFailure, "Proton Drive confirmed the upload, but the uploaded file couldn't be found"));
                    absent.Add(resultId);
                    break;
            }
        }

        journal.Attempts.MarkSeenByEngine(seen);
        Unconfirmed = unconfirmed;
        UnconfirmedNodes = [.. absent.Distinct(StringComparer.Ordinal)];
        return unconfirmed.Count > 0;
    }

    /// <summary>The outcome an exception from a request implies about whether the service applied it.</summary>
    internal static AttemptState Classify(Exception exception) => exception switch
    {
        FileSystemClientException { ErrorCode: FileSystemErrorCode.TimedOut or FileSystemErrorCode.NetworkError or FileSystemErrorCode.ServerError or FileSystemErrorCode.Unknown or FileSystemErrorCode.Offline } => AttemptState.Uncertain,
        FileSystemClientException => AttemptState.NotCommitted,
        OperationCanceledException => AttemptState.Uncertain,
        _ => AttemptState.Uncertain,
    };

    /// <summary>
    /// Whether the engine has recorded a commit. A create is recorded once the engine's tree holds its node, whatever
    /// revision it has reached since. A revision is recorded once the tree holds it, or once a later write of this client
    /// to the same node followed it, since only the newest write can be one the engine has not caught up with. Either is
    /// recorded once this client has removed the node, which it decided knowing the node.
    /// </summary>
    private static bool Recorded(
        (Attempt Attempt, string ResultId, string? ResultRevision) commit,
        Func<string, (bool Known, string? RevisionId)> engineHolds,
        Func<string, bool>? removedByClient,
        IReadOnlyDictionary<string, string> newest)
    {
        var (known, revision) = engineHolds(commit.ResultId);
        if (!known)
        {
            return removedByClient?.Invoke(commit.ResultId) == true;
        }

        return commit.Attempt.Kind != AttemptKind.CreateRevision
            || commit.ResultRevision is null
            || revision == commit.ResultRevision
            || (newest.TryGetValue(commit.ResultId, out var latest) && latest != commit.Attempt.AttemptId);
    }

    private static FileSystemClientException<string> NotRecorded(Exception exception) =>
        new("Couldn't save the planned change. Nothing will be sent until it can be saved", FileSystemErrorCode.LocalStorageError, default, exception);

    private static FileSystemClientException<string> Unproved(string target) =>
        new("Couldn't confirm an earlier change. No further changes will be sent until it can be checked", FileSystemErrorCode.Offline, target);

    /// <summary>
    /// Whether the node's claimed SHA-1 is the one recorded for the attempt's content; an attempt that recorded none
    /// cannot be contradicted by it.
    /// </summary>
    private bool SentThisContent(string attemptId, RemoteNode node)
    {
        var recorded = journal.Attempts.ContentDigest(attemptId);
        return recorded is null || (node.ClaimedSha1 is { } claimed && Convert.ToHexStringLower(claimed.Span) == recorded);
    }

    private string Begin(AttemptKind kind, string target, string name)
    {
        var attemptId = Guid.NewGuid().ToString("N");
        try
        {
            journal.Attempts.Dispatch(new Attempt(attemptId, rootId, kind, target, name, AttemptState.Dispatched), time.GetUtcNow());
        }
        catch (Exception exception) when (exception is not FileSystemClientException and not OperationCanceledException)
        {
            throw NotRecorded(exception);
        }

        return attemptId;
    }

    /// <summary>Settles an attempt, keeping the settlement in memory when the journal cannot write it.</summary>
    private void Record(string attemptId, AttemptState state, NodeInfo<string>? result = null)
    {
        _pending.Enqueue(new PendingSettlement(attemptId, state, result?.Id, result?.RevisionId));
        try
        {
            FlushPending();
        }
        catch (FileSystemClientException<string>)
        {
            // Kept in memory and written before the next request is sent.
        }
    }

    /// <summary>Writes every settlement waiting in memory, refusing with the contract's error while the journal cannot.</summary>
    private void FlushPending()
    {
        lock (_flushing)
        {
            while (_pending.TryPeek(out var pending))
            {
                try
                {
                    if (pending.ResultId is { } resultId)
                    {
                        journal.Attempts.SettleWithResult(pending.AttemptId, pending.State, resultId, pending.ResultRevision);
                    }
                    else
                    {
                        journal.Attempts.Settle(pending.AttemptId, pending.State);
                    }
                }
                catch (Exception exception) when (exception is not FileSystemClientException and not OperationCanceledException)
                {
                    throw NotRecorded(exception);
                }

                _pending.TryDequeue(out _);
            }
        }
    }

    private void RecordDigest(string attemptId, ReadOnlyMemory<byte> sha1)
    {
        try
        {
            journal.Attempts.RecordContentDigest(attemptId, sha1);
        }
        catch (Exception exception) when (exception is not FileSystemClientException and not OperationCanceledException)
        {
            throw NotRecorded(exception);
        }
    }

    /// <summary>Resolves uncertain attempts at a name: returns the node to adopt, or null when none committed.</summary>
    private async Task<NodeInfo<string>?> ResolveByNameAsync(AttemptKind kind, string parent, string name, long expectedSize, CancellationToken cancellationToken)
    {
        var uncertain = journal.Attempts.Uncertain(rootId, parent, name);
        if (uncertain.Count == 0)
        {
            return null;
        }

        var lookup = await inspector.FindChildAsync(parent, name, cancellationToken).ConfigureAwait(false);
        if (lookup.Kind == RemoteLookupKind.Unreadable)
        {
            throw Unproved(parent);
        }

        string? adoptedAttempt = null;
        if (lookup is { Kind: RemoteLookupKind.Live, Node: { } node })
        {
            if (kind == AttemptKind.CreateFolder && node.IsDirectory)
            {
                adoptedAttempt = uncertain[0].AttemptId;
            }
            else if (kind == AttemptKind.CreateFile && !node.IsDirectory && (expectedSize < 0 || node.Size == expectedSize))
            {
                adoptedAttempt = uncertain.FirstOrDefault(attempt => attempt.AttemptId == node.AttemptId && SentThisContent(attempt.AttemptId, node))?.AttemptId;
            }
        }

        var adoptedInfo = adoptedAttempt is null
            ? null
            : await GetInfoAsync(NodeInfo<string>.Empty().WithId(lookup.Node!.Id).WithParentId(parent).WithName(name), cancellationToken).ConfigureAwait(false);
        foreach (var attempt in uncertain)
        {
            var adopting = attempt.AttemptId == adoptedAttempt;
            Record(attempt.AttemptId, adopting ? AttemptState.Adopted : AttemptState.NotCommitted, adopting ? adoptedInfo : null);
        }

        return adoptedInfo;
    }

    /// <summary>A settlement waiting to be written, with the node and revision a commit produced.</summary>
    private sealed record PendingSettlement(string AttemptId, AttemptState State, string? ResultId, string? ResultRevision);

    /// <summary>
    /// A destination that records whether its commit was confirmed, rejected or left uncertain. Proton's uploader commits
    /// while the content is written, so a write that returns has committed, and a write that fails or is abandoned after
    /// it began may have committed unless its own content was refused before the last bytes; only a clean rejection from
    /// the service, or a refusal before completion, is recorded as not committed.
    /// </summary>
    private sealed class TrackedRevision(IDestinationRevision<string> inner, AttemptGuard guard, string attemptId) : DelegatingDestinationRevision<string>(inner)
    {
        private bool _settled;
        private bool _contentStarted;

        public override Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            if (expectedChecksum.Sha1 is { } sha1)
            {
                guard.RecordDigest(attemptId, sha1);
            }

            return WriteAsync();

            async Task WriteAsync()
            {
                _contentStarted = true;
                try
                {
                    await Inner.WriteContentAsync(source, expectedChecksum, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Settle(source is IRefusableContent { Refused: true } ? AttemptState.NotCommitted : Classify(exception));
                    throw;
                }

                Settle(AttemptState.Committed, Inner.FileInfo);
            }
        }

        public override async Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            try
            {
                var result = await Inner.FinishAsync(expectedChecksum, cancellationToken).ConfigureAwait(false);
                Settle(AttemptState.Committed, result);
                return result;
            }
            catch (Exception exception)
            {
                Settle(Classify(exception));
                throw;
            }
        }

        public override async ValueTask DisposeAsync()
        {
            // Abandoned before its content was written, a revision was never applied and the SDK removes its own draft;
            // abandoned after, it may have been, and only reconciliation can say.
            Settle(_contentStarted ? AttemptState.Uncertain : AttemptState.NotCommitted);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private void Settle(AttemptState state, NodeInfo<string>? result = null)
        {
            if (!_settled)
            {
                _settled = true;
                guard.Record(attemptId, state, result);
            }
        }
    }

    /// <summary>
    /// A destination standing for a node already proved to hold the content: it asks the engine for no content, and its
    /// commit returns that node.
    /// </summary>
    private sealed class AdoptedRevision(NodeInfo<string> requested, NodeInfo<string> adopted) : IDestinationRevision<string>
    {
        public NodeInfo<string> FileInfo => requested;

        public NodeInfo<string> BackupInfo { get; set; } = NodeInfo<string>.Empty();

        public bool ImmediateHydrationRequired => false;

        public bool ChecksumVerificationEnabled => false;

        public bool CanGetContentStream => false;

        public Stream GetContentStream() => throw new NotSupportedException("An adopted node takes no content.");

        public Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => Task.FromResult(adopted);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
