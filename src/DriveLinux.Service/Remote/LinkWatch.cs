using System.Net.Sockets;
using System.Runtime.CompilerServices;
using DriveLinux.Sync;

namespace DriveLinux.Service.Remote;

/// <summary>
/// Counts the failures of the link to Proton under the remote Drive's calls, for the driver to end a run on. A read
/// commits nothing, so a read that times out or cannot connect is a failed link. A change, a create, a move, a removal
/// or an upload counts only when it could not connect at all, or when its transfer failed for want of the link: a change
/// that times out may have been committed with its answer lost, which the attempt guard settles within the run. A
/// connection whose certificate is refused is one that could not be made: nothing is sent over it, and no retry within
/// the run brings Proton's key back, so it ends the run as a dead link does and the root reports why.
/// </summary>
internal sealed class LinkWatch(IDriveNodes inner) : IDriveNodes, ILinkState
{
    private long _failures;
    private string? _lastFailure;

    public long Failures => Interlocked.Read(ref _failures);

    public string? LastFailure => Volatile.Read(ref _lastFailure);

    /// <summary>Whether an exception is a link failure for a call of the given kind.</summary>
    public static bool IsLinkFailure(Exception exception, bool read)
    {
        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case TransferLinkFailedException:
                case HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ProxyTunnelError or HttpRequestError.SecureConnectionError }:
                case SocketException:
                case Polly.CircuitBreaker.BrokenCircuitException:
                    return true;
            }
        }

        return read && Transfers.IsTimeout(exception);
    }

    public Task<DriveNode?> GetAsync(string uid, CancellationToken cancellationToken) =>
        WatchAsync(read: true, () => inner.GetAsync(uid, cancellationToken));

    public IAsyncEnumerable<DriveNode> GetManyAsync(IReadOnlyCollection<string> uids, CancellationToken cancellationToken) =>
        WatchAll(inner.GetManyAsync(uids, cancellationToken), cancellationToken);

    public IAsyncEnumerable<DriveNode> ChildrenAsync(string folderUid, CancellationToken cancellationToken) =>
        WatchAll(inner.ChildrenAsync(folderUid, cancellationToken), cancellationToken);

    public Task<DriveNode> CreateFolderAsync(string parentUid, string name, CancellationToken cancellationToken) =>
        WatchAsync(read: false, () => inner.CreateFolderAsync(parentUid, name, cancellationToken));

    public Task MoveAsync(string uid, string currentParentUid, string currentName, string targetParentUid, string targetName, CancellationToken cancellationToken) =>
        WatchAsync(read: false, () => inner.MoveAsync(uid, currentParentUid, currentName, targetParentUid, targetName, cancellationToken));

    public Task TrashAsync(string uid, CancellationToken cancellationToken) =>
        WatchAsync(read: false, () => inner.TrashAsync(uid, cancellationToken));

    public Task RestoreAsync(string uid, CancellationToken cancellationToken) =>
        WatchAsync(read: false, () => inner.RestoreAsync(uid, cancellationToken));

    public IAsyncEnumerable<string> TrashedAsync(CancellationToken cancellationToken) =>
        WatchAll(inner.TrashedAsync(cancellationToken), cancellationToken);

    public Task DeleteForGoodAsync(IReadOnlyCollection<string> uids, CancellationToken cancellationToken) =>
        WatchAsync(read: false, () => inner.DeleteForGoodAsync(uids, cancellationToken));

    public async Task<IDriveUpload> BeginFileAsync(string parentUid, string name, string mediaType, long size, DateTime? lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken) =>
        new Upload(await WatchAsync(read: false, () => inner.BeginFileAsync(parentUid, name, mediaType, size, lastWriteTimeUtc, attemptId, cancellationToken)).ConfigureAwait(false), this);

    public async Task<IDriveUpload> BeginRevisionAsync(string activeRevisionUid, long size, DateTime lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken) =>
        new Upload(await WatchAsync(read: false, () => inner.BeginRevisionAsync(activeRevisionUid, size, lastWriteTimeUtc, attemptId, cancellationToken)).ConfigureAwait(false), this);

    public async Task<IDriveDownload> OpenAsync(string revisionUid, CancellationToken cancellationToken) =>
        new Download(await WatchAsync(read: true, () => inner.OpenAsync(revisionUid, cancellationToken)).ConfigureAwait(false), this);

    public IAsyncEnumerable<DriveChange> ChangesAsync(string rootUid, string? cursor, CancellationToken cancellationToken) =>
        WatchAll(inner.ChangesAsync(rootUid, cursor, cancellationToken), cancellationToken);

    private async Task WatchAsync(bool read, Func<Task> run) =>
        await WatchAsync<bool>(read, async () =>
        {
            await run().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);

    private async Task<T> WatchAsync<T>(bool read, Func<Task<T>> run)
    {
        try
        {
            return await run().ConfigureAwait(false);
        }
        catch (Exception exception) when (IsLinkFailure(exception, read))
        {
            Count(exception);
            throw;
        }
    }

    /// <summary>Records a link failure, its description written before the count rises so a reader of the count finds it.</summary>
    private void Count(Exception exception)
    {
        Volatile.Write(ref _lastFailure, FailureText.Describe(exception));
        Interlocked.Increment(ref _failures);
    }

    /// <summary>A listing is a read, so its failure part-way through counts as its failure at the start would.</summary>
    private async IAsyncEnumerable<T> WatchAll<T>(IAsyncEnumerable<T> items, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var enumerator = items.GetAsyncEnumerator(cancellationToken);
        await using (enumerator.ConfigureAwait(false))
        {
            while (true)
            {
                bool more;
                try
                {
                    more = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (IsLinkFailure(exception, read: true))
                {
                    Count(exception);
                    throw;
                }

                if (!more)
                {
                    yield break;
                }

                yield return enumerator.Current;
            }
        }
    }

    private sealed class Upload(IDriveUpload inner, LinkWatch watch) : IDriveUpload
    {
        public Task<(string NodeUid, string RevisionUid)> SendAsync(Stream content, ReadOnlyMemory<byte>? expectedSha1, CancellationToken cancellationToken) =>
            watch.WatchAsync(read: false, () => inner.SendAsync(content, expectedSha1, cancellationToken));

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class Download(IDriveDownload inner, LinkWatch watch) : IDriveDownload
    {
        public Task CopyToAsync(Stream destination, CancellationToken cancellationToken) =>
            watch.WatchAsync(read: true, () => inner.CopyToAsync(destination, cancellationToken));

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
