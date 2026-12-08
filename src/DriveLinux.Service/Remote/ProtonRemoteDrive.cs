using System.Runtime.CompilerServices;
using DriveLinux.Sync;
using System.Text.Json;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Account;
using Proton.Drive.Sdk.Events;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Nodes.Download;
using Proton.Drive.Sdk.Nodes.Move;
using Proton.Drive.Sdk.Nodes.Upload;
using Proton.Sdk;
using Proton.Sdk.Caching;
using Proton.Sdk.Telemetry;

namespace DriveLinux.Service.Remote;

/// <summary>
/// The remote Drive through the official SDK's Drive client, over a session resumed from the store. The client carries
/// the session's stable client identifier, because the SDK recognises its own interrupted drafts by it; its cache is
/// the encrypted Drive cache under the store's key, and the account keys it unlocks are held only in memory. It reports
/// the session ended once Proton refuses the session's refresh, as it does for a revoked session, or once a sign-out
/// it was asked for has ended the session, each with its own reason.
/// </summary>
internal sealed class ProtonRemoteDrive : IRemoteDrive, IDriveNodes, ISessionState, IAccountReader, ISessionEnder
{
    /// <summary>Why the session ended when Proton refused its refresh rather than a sign-out ending it.</summary>
    internal const string RefusedReason = "Proton Drive couldn't renew your sign-in. Sign in again";
    private const string SignedOutReason = "Signed out on this computer. Sign in again to sync";

    /// <summary>Proton's answer to an identity it does not recognise, an event cursor among them.</summary>
    private const int InvalidId = 2061;

    private readonly ICacheRepository _driveCache;
    private readonly InMemoryCacheRepository _unlockedKeys = new();
    private readonly ProtonDriveClient _client;
    private readonly IHttpClientFactory _http;
    private readonly ProtonApiSession _session;
    private bool _signingOut;

    public ProtonRemoteDrive(ProtonApiSession session, ICacheRepository driveCache, string clientUid)
    {
        _session = session;
        session.Ended += () => Ended = _signingOut ? SignedOutReason : RefusedReason;
        _driveCache = driveCache;
        // The account module's HTTP clients carry a resilience handler whose defaults end any request after 10 seconds per
        // attempt and 30 in all, which no 4 MiB block can meet on a slow uplink, so a block would never finish uploading.
        // Each attempt is given the storage timeout instead, and each request the stall limit; ordinary API calls stay
        // bounded by the SDK's own 30-second client timeout.
        var http = _http = session.CreateHttpClientFactory(
            session.AccountBaseUrl,
            attemptTimeout: TimeSpan.FromSeconds(Transfers.StorageTimeoutSeconds),
            totalTimeout: Transfers.StallLimit);
        var account = new ProtonAccountClient(http, _unlockedKeys, session.SessionSecretCache, NullTelemetry.Instance);
        _client = new ProtonDriveClient(http, account, driveCache, SmallUploadFeatureFlags.Instance, NullTelemetry.Instance, new ProtonDriveClientOptions(Uid: clientUid, StorageApiTimeoutSecondsOverride: Transfers.StorageTimeoutSeconds));
    }

    public string? Ended { get; private set; }

    /// <summary>
    /// Ends the session on Proton, as signing out does. The account module raises the session's end only once Proton
    /// accepts it, so a refused or unreachable request leaves the session running and is thrown.
    /// </summary>
    /// <remarks>
    /// A session Proton already refused counts as ended to the account module, which then reports the sign-out done
    /// without sending it and without raising the end again. The end is therefore recorded here as a sign-out whenever
    /// the account module reports it, so the refused session's recovery stops and never resumes a session signed out on
    /// this computer.
    /// </remarks>
    public async Task EndSessionAsync()
    {
        _signingOut = true;
        try
        {
            if (!await _session.EndAsync().ConfigureAwait(false))
            {
                throw new InvalidOperationException("Proton Drive didn't confirm sign-out");
            }
        }
        catch
        {
            _signingOut = false;
            throw;
        }

        Ended = SignedOutReason;
    }

    /// <summary>
    /// Reads the account's address and storage with the same request the account module makes for its user record,
    /// through the session's own clients, so it carries the session's authorisation and every handler the client adds.
    /// </summary>
    public async Task<AccountSummary> AccountAsync(CancellationToken cancellationToken)
    {
        using var client = _http.CreateClient();
        using var response = await client.GetAsync(new Uri("core/v4/users", UriKind.Relative), cancellationToken).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var answer = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
        return AccountSummary.FromUserResponse(answer.RootElement);
    }

    public async Task<RemoteEntry> MyFilesAsync(CancellationToken cancellationToken) =>
        Entry(await _client.GetMyFilesFolderAsync(cancellationToken).ConfigureAwait(false));

    public async IAsyncEnumerable<RemoteEntry> SharedWithMeAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var node in _client.EnumerateNodesAsync(_client.EnumerateSharedWithMeNodeUidsAsync(cancellationToken), cancellationToken).ConfigureAwait(false))
        {
            yield return Entry(node);
        }
    }

    public async IAsyncEnumerable<RemoteEntry> ChildrenAsync(string folderUid, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var children = _client.EnumerateFolderChildrenNodeUidsAsync(NodeUid.Parse(folderUid), cancellationToken);
        await foreach (var node in _client.EnumerateNodesAsync(children, cancellationToken).ConfigureAwait(false))
        {
            yield return Entry(node);
        }
    }

    public async Task<RemoteEntry> CreateFolderAsync(string parentUid, string name, CancellationToken cancellationToken)
    {
        try
        {
            return Entry(await _client.CreateFolderAsync(NodeUid.Parse(parentUid), name, lastModificationTime: null, cancellationToken).ConfigureAwait(false));
        }
        catch (NodeWithSameNameExistsException exception)
        {
            throw new RemoteNameTakenException($"This folder already contains an item named {name}", exception);
        }
    }

    public async Task<DriveNode?> GetAsync(string uid, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.GetNodeAsync(NodeUid.Parse(uid), cancellationToken).ConfigureAwait(false) is { } node ? Plain(node) : null;
        }
        catch (Exception exception) when (exception is NodeNotFoundException or Proton.Sdk.Api.ProtonApiException { Code: 2501 })
        {
            // 2501 is Proton's does-not-exist answer, Proton.Drive.Sdk.Api.DriveApiResponseCodes.DoesNotExist.
            return null;
        }
    }

    public async IAsyncEnumerable<DriveNode> GetManyAsync(IReadOnlyCollection<string> uids, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var parsed = uids.Select(uid => NodeUid.Parse(uid)).ToAsyncEnumerable();
        await foreach (var node in _client.EnumerateNodesAsync(parsed, cancellationToken).ConfigureAwait(false))
        {
            yield return Plain(node);
        }
    }

    async IAsyncEnumerable<DriveNode> IDriveNodes.ChildrenAsync(string folderUid, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var children = _client.EnumerateFolderChildrenNodeUidsAsync(NodeUid.Parse(folderUid), cancellationToken);
        await foreach (var node in _client.EnumerateNodesAsync(children, cancellationToken).ConfigureAwait(false))
        {
            if (node.TrashTime is null)
            {
                yield return Plain(node);
            }
        }
    }

    async Task<DriveNode> IDriveNodes.CreateFolderAsync(string parentUid, string name, CancellationToken cancellationToken) =>
        Plain(await _client.CreateFolderAsync(NodeUid.Parse(parentUid), name, lastModificationTime: null, cancellationToken).ConfigureAwait(false));

    public async Task MoveAsync(string uid, string currentParentUid, string currentName, string targetParentUid, string targetName, CancellationToken cancellationToken)
    {
        var item = new NodeMoveItem(NodeUid.Parse(uid), NodeUid.Parse(currentParentUid), currentName, targetName);
        var results = _client.MoveNodesAsync([item], NodeUid.Parse(targetParentUid), cancellationToken);
        await OneOutcomeAsync(uid, results.Select(result => (result.NodeUid, result.Result)), cancellationToken).ConfigureAwait(false);
    }

    public Task TrashAsync(string uid, CancellationToken cancellationToken) =>
        OneOutcomeAsync(uid, _client.TrashNodesAsync([NodeUid.Parse(uid)], cancellationToken).Select(result => (result.NodeUid, result.Result)), cancellationToken);

    public Task RestoreAsync(string uid, CancellationToken cancellationToken) =>
        OneOutcomeAsync(uid, _client.RestoreNodesAsync([NodeUid.Parse(uid)], cancellationToken).Select(result => (result.NodeUid, result.Result)), cancellationToken);

    public async IAsyncEnumerable<string> TrashedAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var uid in _client.EnumerateTrashNodeUidsAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return uid.ToString();
        }
    }

    public async Task DeleteForGoodAsync(IReadOnlyCollection<string> uids, CancellationToken cancellationToken)
    {
        var outstanding = uids.ToHashSet(StringComparer.Ordinal);
        await foreach (var result in _client.DeleteNodesAsync(uids.Select(uid => NodeUid.Parse(uid)), cancellationToken).ConfigureAwait(false))
        {
            if (result.Result.TryGetError(out var error))
            {
                throw error;
            }

            outstanding.Remove(result.NodeUid.ToString());
        }

        if (outstanding.Count > 0)
        {
            throw new InvalidOperationException($"Proton Drive didn't confirm the result for {string.Join(", ", outstanding)}");
        }
    }

    public async Task<IDriveUpload> BeginFileAsync(string parentUid, string name, string mediaType, long size, DateTime? lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken) =>
        new SdkUpload(await _client.GetFileUploaderAsync(
            NodeUid.Parse(parentUid),
            name,
            mediaType,
            size,
            UploadMetadata(lastWriteTimeUtc, attemptId),
            overrideExistingDraftByOtherClient: false,
            cancellationToken).ConfigureAwait(false));

    public async Task<IDriveUpload> BeginRevisionAsync(string activeRevisionUid, long size, DateTime lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken) =>
        new SdkUpload(await _client.GetFileRevisionUploaderAsync(RevisionUid.Parse(activeRevisionUid), size, UploadMetadata(lastWriteTimeUtc, attemptId), cancellationToken).ConfigureAwait(false));

    public async Task<IDriveDownload> OpenAsync(string revisionUid, CancellationToken cancellationToken) =>
        new SdkDownload(await _client.GetFileDownloaderAsync(RevisionUid.Parse(revisionUid), cancellationToken).ConfigureAwait(false));

    public async IAsyncEnumerable<DriveChange> ChangesAsync(string rootUid, string? cursor, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var root = await _client.GetNodeAsync(NodeUid.Parse(rootUid), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The Proton Drive folder is missing, so its changes couldn't be checked");
        var from = cursor is null ? (DriveEventId?)null : (DriveEventId)cursor;
        var changes = _client.EnumerateEventsAsync(root.TreeEventScopeId, from, cancellationToken).GetAsyncEnumerator(cancellationToken);
        await using (changes.ConfigureAwait(false))
        {
            var first = true;
            while (true)
            {
                bool more;
                var unrecognised = false;
                try
                {
                    more = await changes.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Proton.Sdk.Api.ProtonApiException exception) when (exception.Code == InvalidId && first && cursor is not null)
                {
                    // Proton recognises no change by the stored cursor, as with one from another volume or a damaged
                    // store, so continuity is lost and the latest change becomes the cursor after the state is read whole.
                    more = false;
                    unrecognised = true;
                }

                if (unrecognised)
                {
                    await foreach (var latest in _client.EnumerateEventsAsync(root.TreeEventScopeId, null, cancellationToken).ConfigureAwait(false))
                    {
                        yield return new DriveChange(latest.Id.ToString(), DriveChangeKind.ContinuityLost);
                    }

                    yield break;
                }

                if (!more)
                {
                    yield break;
                }

                first = false;
                var change = changes.Current;
                yield return change switch
                {
                    NodeUpdatedEvent updated => new DriveChange(updated.Id.ToString(), DriveChangeKind.NodeUpdated, updated.NodeUid.ToString(), updated.ParentNodeUid?.ToString(), updated.IsTrashed),
                    NodeDeletedEvent deleted => new DriveChange(deleted.Id.ToString(), DriveChangeKind.NodeDeleted, deleted.NodeUid.ToString(), deleted.ParentNodeUid?.ToString()),
                    EventsCursorAdvancedEvent => new DriveChange(change.Id.ToString(), DriveChangeKind.CursorAdvanced),
                    EventsScopeAccessLostEvent => new DriveChange(change.Id.ToString(), DriveChangeKind.ScopeAccessLost),

                    // Continuity lost, and any kind of change this client does not know, are answered by reading the state again.
                    _ => new DriveChange(change.Id.ToString(), DriveChangeKind.ContinuityLost),
                };
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _driveCache.DisposeAsync().ConfigureAwait(false);
        _unlockedKeys.Dispose();
    }

    /// <summary>The modification time to claim, when one is known, and the attempt identifier signed into the revision.</summary>
    private static FileUploadMetadata UploadMetadata(DateTime? lastWriteTimeUtc, string? attemptId) => new()
    {
        LastModificationTime = lastWriteTimeUtc is { } time && time != default ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)) : null,
        AdditionalMetadata = attemptId is null ? null : [new AdditionalMetadataProperty(SignedMetadata.AttemptProperty, JsonSerializer.SerializeToElement(attemptId))],
    };

    /// <summary>
    /// The outcome the SDK reports for the one node of a batch call. A batch that reports nothing for the node leaves its
    /// outcome unknown, so it fails rather than counting as done.
    /// </summary>
    internal static async Task OneOutcomeAsync(string uid, IAsyncEnumerable<(NodeUid NodeUid, Proton.Sdk.Result<Exception> Result)> results, CancellationToken cancellationToken)
    {
        await foreach (var (node, result) in results.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (node.ToString() != uid)
            {
                continue;
            }

            if (result.TryGetError(out var error))
            {
                throw error;
            }

            return;
        }

        throw new InvalidOperationException($"Proton Drive didn't confirm the result for {uid}");
    }

    /// <summary>
    /// A node in plain terms. Only a file node carries a revision; a node of any other kind than file or folder is
    /// reported as a file without one. The outcome of verifying the signatures over its name and its keys travels with
    /// it, the weaker of the two, so a decrypted name whose signature failed never reads as ordinary trusted metadata.
    /// </summary>
    internal static DriveNode Plain(Node node)
    {
        var (nameAuthorship, nameFailure) = Judge(node.NameAuthor);
        var (keyAuthorship, keyFailure) = Judge(node.KeyAuthor);
        return new(
            node.Uid.ToString(),
            node.ParentUid?.ToString(),
            node.Name.TryGetValueElseError(out var name, out _) ? name : null,
            node is FolderNode,
            node.TrashTime is not null,
            node is FileNode file ? ActiveRevision(file.ActiveRevision) : null,
            (Authorship)Math.Max((int)nameAuthorship, (int)keyAuthorship),
            nameFailure ?? keyFailure)
        {
            MediaType = (node as FileNode)?.MediaType,
            TrashTime = node.TrashTime,
        };
    }

    /// <summary>
    /// What an authorship result proves: a verified identity, an author with none, or a failure, with the reason the SDK
    /// gave and the cause beneath it, such as keys that could not be retrieved. A missing result is content from before
    /// content was signed, and proves no author.
    /// </summary>
    private static (Authorship Authorship, string? Failure) Judge(Result<Author, SignatureVerificationError>? result)
    {
        if (result is not { } outcome)
        {
            return (Authorship.Anonymous, null);
        }

        if (!outcome.TryGetValueElseError(out var author, out var error))
        {
            return (Authorship.Failed, error.FlattenMessage());
        }

        return (author.TryGetIdentity(out _) ? Authorship.Verified : Authorship.Anonymous, null);
    }

    private static DriveRevision ActiveRevision(Revision revision) =>
        new(
            revision.Uid.ToString(),
            revision.ClaimedSize,
            revision.StorageSize,
            revision.ClaimedDigests.Sha1,
            revision.ClaimedAdditionalMetadata?.Where(property => property.Name == SignedMetadata.AttemptProperty).Select(property => SignedMetadata.Text(property.Value)).FirstOrDefault(),
            revision.CreationTime,
            revision.ClaimedModificationTime,
            revision.ClaimedDigests.Sha1Verified,
            Judge(revision.ContentAuthor).Authorship);

    private static RemoteEntry Entry(Node node) =>
        new(
            node.Uid.ToString(),
            node.Name.TryGetValueElseError(out var name, out _) ? name : null,
            node is FolderNode,
            node.TrashTime is not null,
            node.NameAuthor.TryGetValueElseError(out var nameAuthor, out _) && nameAuthor.TryGetIdentity(out _)
                && node.KeyAuthor.TryGetValueElseError(out var keyAuthor, out _) && keyAuthor.TryGetIdentity(out _));

    /// <summary>
    /// An upload through the SDK. The SDK pauses a transfer on an error it can resume from; it is resumed a bounded number
    /// of times, <see cref="Transfers.ResumeDelay"/> apart, as <see cref="Transfers.ResumeWhilePausedAsync"/> states, and
    /// the transfer's final outcome is then read, so a failure is raised rather than waited on. A transfer that reports no progress for
    /// <see cref="Transfers.StallLimit"/>, paused or not, is abandoned as timed out.
    /// </summary>
    private sealed class SdkUpload(FileUploader uploader) : IDriveUpload
    {
        public Task<(string NodeUid, string RevisionUid)> SendAsync(Stream content, ReadOnlyMemory<byte>? expectedSha1, CancellationToken cancellationToken) =>
            Transfers.WatchedAsync(
                async watch =>
                {
                    Func<ReadOnlyMemory<byte>>? expected = expectedSha1 is { } sha1 ? () => sha1 : null;
                    var controller = uploader.UploadFromStream(content, [], (_, _) => watch.Progressed(), expected, watch.Token);
                    await using (controller.ConfigureAwait(false))
                    {
                        await Transfers.ResumeWhilePausedAsync(() => controller.IsPaused, controller.Resume, () => controller.Completion, watch.Token).ConfigureAwait(false);
                        var result = await controller.Completion.ConfigureAwait(false);
                        return (result.NodeUid.ToString(), result.RevisionUid.ToString());
                    }
                },
                cancellationToken);

        public ValueTask DisposeAsync()
        {
            uploader.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A download through the SDK, resumed and watched for stalls as an upload is. A download commits nothing, so a request
    /// of it that times out is a failed link rather than an answer that may have been lost, and is reported as one. A
    /// download whose bytes all arrived but whose manifest failed verification is refused as an integrity failure rather
    /// than accepted.
    /// </summary>
    private sealed class SdkDownload(FileDownloader downloader) : IDriveDownload
    {
        public Task CopyToAsync(Stream destination, CancellationToken cancellationToken) =>
            Transfers.WatchedAsync(
                async watch =>
                {
                    var controller = downloader.DownloadToStream(destination, (_, _) => watch.Progressed(), watch.Token);
                    await using (controller.ConfigureAwait(false))
                    {
                        await Transfers.ResumeWhilePausedAsync(() => controller.IsPaused, controller.Resume, () => controller.Completion, watch.Token).ConfigureAwait(false);
                        await controller.Completion.ConfigureAwait(false);
                        if (controller.GetIsDownloadCompleteWithVerificationIssue())
                        {
                            throw new DataIntegrityException("The file arrived, but its contents couldn't be verified");
                        }
                    }

                    return true;
                },
                cancellationToken,
                timeoutIsLinkFailure: true);

        public ValueTask DisposeAsync()
        {
            downloader.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>How a paused transfer is resumed, and when a transfer that makes no progress is given up.</summary>
internal static class Transfers
{
    public const int Resumes = 5;

    /// <summary>
    /// How long one storage request, a block's upload or download, may take in the SDK. It is the SDK's own default,
    /// given explicitly so that <see cref="StallLimit"/> is derived from the value in force.
    /// </summary>
    public const int StorageTimeoutSeconds = 300;

    public static readonly TimeSpan ResumeDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest a transfer may report no progress before it is abandoned as timed out. Progress is reported per
    /// finished block, so a link that carries a block within one storage request's timeout keeps a transfer alive, and a
    /// link that cannot is already failing inside the SDK. Without this limit, the SDK's retry of each block and the
    /// resumes here hold a transfer over a dead link for more than an hour.
    /// </summary>
    public static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(StorageTimeoutSeconds + 30);

    /// <summary>
    /// Runs a transfer under a <see cref="StallWatch"/>. When it stalls, whatever the transfer then throws is reported as
    /// a <see cref="TransferLinkFailedException"/>, which the error map gives the contract's network-error code, because a
    /// link that carried nothing for the whole limit has failed. With <paramref name="timeoutIsLinkFailure"/>, for a
    /// transfer that commits nothing, a timeout is reported the same way. The caller's own cancellation stays a
    /// cancellation.
    /// </summary>
    public static async Task<T> WatchedAsync<T>(Func<StallWatch, Task<T>> transfer, CancellationToken cancellationToken, TimeSpan? limit = null, bool timeoutIsLinkFailure = false)
    {
        using var watch = new StallWatch(limit ?? StallLimit, now: null, runTimer: true, cancellationToken);
        try
        {
            return await transfer(watch).ConfigureAwait(false);
        }
        catch (Exception exception) when (watch.Stalled && !cancellationToken.IsCancellationRequested)
        {
            throw new TransferLinkFailedException($"The transfer made no progress for {(limit ?? StallLimit).TotalSeconds:0} seconds", exception);
        }
        catch (Exception exception) when (timeoutIsLinkFailure && IsTimeout(exception) && !cancellationToken.IsCancellationRequested)
        {
            throw new TransferLinkFailedException("A download request timed out", exception);
        }
    }

    /// <summary>Whether an exception, or one it wraps, is a request that ran out of time, by the client's own timeout or the resilience handler's.</summary>
    public static bool IsTimeout(Exception exception)
    {
        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            if (inner is TimeoutException or Polly.Timeout.TimeoutRejectedException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Waits for a transfer to complete, resuming it while the SDK has paused it on a resumable error: at most
    /// <see cref="Resumes"/> times once the transfer has run, and once more where it is already paused when the wait
    /// begins. A transfer still paused after the last resume is left paused, and its own failure is left for the caller
    /// to read from its completion.
    /// </summary>
    /// <param name="isPaused">Whether the SDK holds the transfer paused.</param>
    /// <param name="resume">Resumes the paused transfer.</param>
    /// <param name="completion">The transfer's completion, awaited after each resume; its failure is swallowed here.</param>
    /// <param name="cancellationToken">Ends the wait before a resume; a cancellation the completion throws is thrown on.</param>
    /// <param name="delay">The wait before each resume; <see cref="ResumeDelay"/> unless given.</param>
    public static async Task ResumeWhilePausedAsync(Func<bool> isPaused, Action resume, Func<Task> completion, CancellationToken cancellationToken, TimeSpan? delay = null)
    {
        for (var attempt = 0; attempt <= Resumes; attempt++)
        {
            if (isPaused())
            {
                await Task.Delay(delay ?? ResumeDelay, cancellationToken).ConfigureAwait(false);
                resume();
            }

            try
            {
                await completion().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The outcome is read by the caller from the completion; only whether the transfer paused matters here.
            }

            if (!isPaused())
            {
                return;
            }
        }
    }
}

/// <summary>
/// A transfer abandoned because the link failed under it: the link carried none of it for the whole stall limit, or a
/// request of a transfer that commits nothing timed out.
/// </summary>
internal sealed class TransferLinkFailedException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// Cancels a transfer that reports no progress for longer than its limit. The time of the latest progress is kept, and
/// it is compared with the clock on a timer running at a tenth of the limit; once a stall is found the token stays
/// cancelled.
/// </summary>
internal sealed class StallWatch : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _cancel;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _limit;
    private readonly Timer? _timer;
    private DateTimeOffset _lastProgress;
    private bool _disposed;

    /// <param name="limit">The longest the transfer may go without progress before it counts as stalled.</param>
    /// <param name="now">The clock; the system clock unless given.</param>
    /// <param name="runTimer">Whether checks run on a timer; without one, only <see cref="Check"/> finds a stall.</param>
    /// <param name="outer">The caller's token, whose cancellation cancels <see cref="Token"/> too.</param>
    public StallWatch(TimeSpan limit, Func<DateTimeOffset>? now, bool runTimer, CancellationToken outer)
    {
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(outer);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _limit = limit;
        _lastProgress = _now();
        _timer = runTimer ? new Timer(_ => Check(), null, limit / 10, limit / 10) : null;
    }

    /// <summary>Cancelled when the caller cancels or the transfer stalls.</summary>
    public CancellationToken Token => _cancel.Token;

    /// <summary>Whether the transfer was found making no progress for longer than the limit.</summary>
    public bool Stalled { get; private set; }

    public void Progressed()
    {
        lock (_gate)
        {
            _lastProgress = _now();
        }
    }

    /// <summary>Compares the latest progress with the clock and cancels the token when the limit has passed.</summary>
    public void Check()
    {
        lock (_gate)
        {
            // A check from a timer callback already under way when the watch was disposed finds nothing to cancel.
            if (_disposed || Stalled || _now() - _lastProgress <= _limit)
            {
                return;
            }

            Stalled = true;
            _cancel.Cancel();
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_gate)
        {
            _disposed = true;
            _cancel.Dispose();
        }
    }
}
