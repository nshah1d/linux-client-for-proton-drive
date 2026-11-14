using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace DriveLinux.Service.Remote;

/// <summary>
/// Writes each call to the remote Drive as it begins and ends, with its duration and how it ended, so a call that never
/// returns shows as a begin with no end. Only node and revision identities are written, never names or content. The
/// service writes through it to standard error when the DRIVE_LINUX_TRACE environment variable is 1.
/// </summary>
internal sealed class TracingDriveNodes(IDriveNodes inner, TextWriter output) : IDriveNodes
{
    public const string Variable = "DRIVE_LINUX_TRACE";

    private readonly Lock _gate = new();
    private long _next;

    public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";

    public Task<DriveNode?> GetAsync(string uid, CancellationToken cancellationToken) =>
        TraceAsync($"get {uid}", () => inner.GetAsync(uid, cancellationToken));

    public IAsyncEnumerable<DriveNode> GetManyAsync(IReadOnlyCollection<string> uids, CancellationToken cancellationToken) =>
        TraceAll($"get-many {uids.Count}", inner.GetManyAsync(uids, cancellationToken), cancellationToken);

    public IAsyncEnumerable<DriveNode> ChildrenAsync(string folderUid, CancellationToken cancellationToken) =>
        TraceAll($"children {folderUid}", inner.ChildrenAsync(folderUid, cancellationToken), cancellationToken);

    public Task<DriveNode> CreateFolderAsync(string parentUid, string name, CancellationToken cancellationToken) =>
        TraceAsync($"create-folder in {parentUid}", () => inner.CreateFolderAsync(parentUid, name, cancellationToken));

    public Task MoveAsync(string uid, string currentParentUid, string currentName, string targetParentUid, string targetName, CancellationToken cancellationToken) =>
        TraceAsync($"move {uid} to {targetParentUid}", () => inner.MoveAsync(uid, currentParentUid, currentName, targetParentUid, targetName, cancellationToken));

    public Task TrashAsync(string uid, CancellationToken cancellationToken) =>
        TraceAsync($"trash {uid}", () => inner.TrashAsync(uid, cancellationToken));

    public Task RestoreAsync(string uid, CancellationToken cancellationToken) =>
        TraceAsync($"restore {uid}", () => inner.RestoreAsync(uid, cancellationToken));

    public IAsyncEnumerable<string> TrashedAsync(CancellationToken cancellationToken) =>
        TraceAll("trashed", inner.TrashedAsync(cancellationToken), cancellationToken);

    public Task DeleteForGoodAsync(IReadOnlyCollection<string> uids, CancellationToken cancellationToken) =>
        TraceAsync($"delete-for-good {uids.Count}", () => inner.DeleteForGoodAsync(uids, cancellationToken));

    public async Task<IDriveUpload> BeginFileAsync(string parentUid, string name, string mediaType, long size, DateTime? lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken) =>
        new Upload(await TraceAsync($"begin-file in {parentUid} {size} bytes", () => inner.BeginFileAsync(parentUid, name, mediaType, size, lastWriteTimeUtc, attemptId, cancellationToken)).ConfigureAwait(false), this, $"in {parentUid}");

    public async Task<IDriveUpload> BeginRevisionAsync(string activeRevisionUid, long size, DateTime lastWriteTimeUtc, string? attemptId, CancellationToken cancellationToken) =>
        new Upload(await TraceAsync($"begin-revision on {activeRevisionUid} {size} bytes", () => inner.BeginRevisionAsync(activeRevisionUid, size, lastWriteTimeUtc, attemptId, cancellationToken)).ConfigureAwait(false), this, $"on {activeRevisionUid}");

    public async Task<IDriveDownload> OpenAsync(string revisionUid, CancellationToken cancellationToken) =>
        new Download(await TraceAsync($"open {revisionUid}", () => inner.OpenAsync(revisionUid, cancellationToken)).ConfigureAwait(false), this, revisionUid);

    public IAsyncEnumerable<DriveChange> ChangesAsync(string rootUid, string? cursor, CancellationToken cancellationToken) =>
        TraceAll($"changes after {cursor ?? "none"}", inner.ChangesAsync(rootUid, cursor, cancellationToken), cancellationToken);

    private async Task TraceAsync(string call, Func<Task> run) =>
        await TraceAsync<bool>(call, async () =>
        {
            await run().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);

    private async Task<T> TraceAsync<T>(string call, Func<Task<T>> run)
    {
        var id = Begin(call);
        var clock = Stopwatch.StartNew();
        try
        {
            var result = await run().ConfigureAwait(false);
            End(id, call, clock, "ok");
            return result;
        }
        catch (Exception exception)
        {
            End(id, call, clock, $"{exception.GetType().Name}");
            throw;
        }
    }

    private async IAsyncEnumerable<T> TraceAll<T>(string call, IAsyncEnumerable<T> items, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var id = Begin(call);
        var clock = Stopwatch.StartNew();
        var count = 0;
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
                catch (Exception exception)
                {
                    End(id, call, clock, $"{exception.GetType().Name} after {count}");
                    throw;
                }

                if (!more)
                {
                    End(id, call, clock, $"ok, {count}");
                    yield break;
                }

                count++;
                yield return enumerator.Current;
            }
        }
    }

    private long Begin(string call)
    {
        var id = Interlocked.Increment(ref _next);
        Write($"begin #{id} {call}");
        return id;
    }

    private void End(long id, string call, Stopwatch clock, string outcome) =>
        Write($"end #{id} {call} after {clock.ElapsedMilliseconds} ms: {outcome}");

    private void Write(string line)
    {
        lock (_gate)
        {
            output.WriteLine($"trace {DateTimeOffset.Now:HH:mm:ss.fff} {line}");
            output.Flush();
        }
    }

    private sealed class Upload(IDriveUpload inner, TracingDriveNodes trace, string target) : IDriveUpload
    {
        public Task<(string NodeUid, string RevisionUid)> SendAsync(Stream content, ReadOnlyMemory<byte>? expectedSha1, CancellationToken cancellationToken) =>
            trace.TraceAsync($"send {target}", () => inner.SendAsync(content, expectedSha1, cancellationToken));

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class Download(IDriveDownload inner, TracingDriveNodes trace, string revisionUid) : IDriveDownload
    {
        public Task CopyToAsync(Stream destination, CancellationToken cancellationToken) =>
            trace.TraceAsync($"copy {revisionUid}", () => inner.CopyToAsync(destination, cancellationToken));

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
