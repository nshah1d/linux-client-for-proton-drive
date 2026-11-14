using System.Diagnostics;
using System.Runtime.CompilerServices;
using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>
/// The remote client as the root's other decorators see it, counting every request it carries into the work ledger: its
/// kind, the entries a listing returns, and the time spent waiting on it, an upload's transfer included. It sits next to
/// the remote adapter itself, so the time it counts is the remote's and not a queue's in front of it.
/// </summary>
internal sealed class CountingRemoteClient(IFileSystemClient<string> origin) : FileSystemClientDecoratorBase<string>(origin)
{
    public override Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        Timed(base.GetInfoAsync(info, cancellationToken));

    public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        WorkLedger.Count(WorkKind.RemoteRequests);
        WorkLedger.Count(WorkKind.RemoteListings);
        await using var entries = base.EnumerateAsync(info, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            var started = Stopwatch.GetTimestamp();
            bool more;
            try
            {
                more = await entries.MoveNextAsync().ConfigureAwait(false);
            }
            finally
            {
                Waited(started);
            }

            if (!more)
            {
                yield break;
            }

            WorkLedger.Count(WorkKind.RemoteEntriesListed);
            yield return entries.Current;
        }
    }

    public override Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        Change(base.CreateDirectoryAsync(info, cancellationToken));

    public override async Task<IDestinationRevision<string>> CreateFileAsync(
        NodeInfo<string> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Proton.Drive.Shared.IO.Progress>? progressCallback,
        CancellationToken cancellationToken) =>
        new CountingRevision(await Change(base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken)).ConfigureAwait(false));

    public override async Task<IDestinationRevision<string>> CreateRevisionAsync(
        NodeInfo<string> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Proton.Drive.Shared.IO.Progress>? progressCallback,
        CancellationToken cancellationToken) =>
        new CountingRevision(await Change(base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken)).ConfigureAwait(false));

    public override Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        Timed(base.OpenFileForReadingAsync(info, cancellationToken));

    public override Task MoveAsync(IReadOnlyList<NodeInfo<string>> sourceNodes, NodeInfo<string> destinationInfo, CancellationToken cancellationToken) =>
        Change(base.MoveAsync(sourceNodes, destinationInfo, cancellationToken));

    public override Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken) =>
        Change(base.MoveAsync(info, destinationInfo, cancellationToken));

    public override Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        Change(base.DeleteAsync(info, cancellationToken));

    public override Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        Change(base.DeletePermanentlyAsync(info, cancellationToken));

    public override Task DeleteRevisionAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        Change(base.DeleteRevisionAsync(info, cancellationToken));

    internal static async Task<T> Timed<T>(Task<T> request)
    {
        WorkLedger.Count(WorkKind.RemoteRequests);
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await request.ConfigureAwait(false);
        }
        finally
        {
            Waited(started);
        }
    }

    internal static async Task Timed(Task request)
    {
        WorkLedger.Count(WorkKind.RemoteRequests);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await request.ConfigureAwait(false);
        }
        finally
        {
            Waited(started);
        }
    }

    internal static void Waited(long started) =>
        WorkLedger.Count(WorkKind.RemoteWaitMicroseconds, (long)Stopwatch.GetElapsedTime(started).TotalMicroseconds);

    private static Task<T> Change<T>(Task<T> request)
    {
        WorkLedger.Count(WorkKind.RemoteChanges);
        return Timed(request);
    }

    private static Task Change(Task request)
    {
        WorkLedger.Count(WorkKind.RemoteChanges);
        return Timed(request);
    }

    /// <summary>A remote revision whose content transfer and commit are timed as remote waits.</summary>
    private sealed class CountingRevision(IDestinationRevision<string> origin) : DelegatingDestinationRevision<string>(origin)
    {
        public override async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                await Inner.WriteContentAsync(source, expectedChecksum, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Waited(started);
            }
        }

        public override Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken) =>
            Timed(Inner.FinishAsync(expectedChecksum, cancellationToken));
    }
}

/// <summary>The remote inspector, counting each of its reads and the time spent waiting on it into the work ledger.</summary>
internal sealed class CountingInspector(IRemoteInspector origin) : IRemoteInspector
{
    public Task<RemoteLookup> GetNodeAsync(string nodeId, CancellationToken cancellationToken) =>
        Inspected(origin.GetNodeAsync(nodeId, cancellationToken));

    public Task<RemoteLookupKind> RootAsync(CancellationToken cancellationToken) =>
        Inspected(origin.RootAsync(cancellationToken));

    public Task<IReadOnlyList<string>?> AncestryAsync(string nodeId, CancellationToken cancellationToken) =>
        Inspected(origin.AncestryAsync(nodeId, cancellationToken));

    public Task<RemoteLookup> FindChildAsync(string parentId, string name, CancellationToken cancellationToken) =>
        Inspected(origin.FindChildAsync(parentId, name, cancellationToken));

    public Task<RemoteFolderListing> ChildrenByNameAsync(string parentId, CancellationToken cancellationToken) =>
        Inspected(origin.ChildrenByNameAsync(parentId, cancellationToken));

    public Task<IReadOnlyDictionary<string, RemoteLookup>> LookupManyAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken) =>
        Inspected(origin.LookupManyAsync(nodeIds, cancellationToken));

    public Task<IReadOnlyDictionary<string, RemoteNode>> NodesAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken) =>
        Inspected(origin.NodesAsync(nodeIds, cancellationToken));

    public Task<IReadOnlyDictionary<string, RemoteNodeState>> StatesAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken) =>
        Inspected(origin.StatesAsync(nodeIds, cancellationToken));

    public IDisposable BeginAttempt(string attemptId) => origin.BeginAttempt(attemptId);

    private static Task<T> Inspected<T>(Task<T> read)
    {
        WorkLedger.Count(WorkKind.RemoteInspections);
        return CountingRemoteClient.Timed(read);
    }
}

/// <summary>An event source as the engine sees it, counting the change entries it delivers into the work ledger.</summary>
internal sealed class CountingEvents<TId>(IEventLogClient<TId> origin) : IEventLogClient<TId>
{
    private EventHandler<EventLogEntriesReceivedEventArgs<TId>>? _received;

    public event EventHandler<EventLogEntriesReceivedEventArgs<TId>> LogEntriesReceived
    {
        add
        {
            if (_received is null)
            {
                origin.LogEntriesReceived += Deliver;
            }

            _received += value;
        }

        remove
        {
            _received -= value;
            if (_received is null)
            {
                origin.LogEntriesReceived -= Deliver;
            }
        }
    }

    public void Enable() => origin.Enable();

    public void Disable() => origin.Disable();

    public Task GetEventsAsync() => origin.GetEventsAsync();

    private void Deliver(object? sender, EventLogEntriesReceivedEventArgs<TId> received)
    {
        WorkLedger.Count(WorkKind.EventsDelivered, received.Entries.Count);
        _received?.Invoke(this, received);
    }
}
