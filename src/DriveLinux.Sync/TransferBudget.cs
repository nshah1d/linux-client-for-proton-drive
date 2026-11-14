using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;

namespace DriveLinux.Sync;

/// <summary>
/// The account's budget of content transfers, shared by every root. A root with no transfer under way is always granted
/// one at once, so a root beside a slow or failing one keeps moving; every further transfer draws on a pool of
/// <see cref="Shared"/>, granted in the order asked. The account therefore never runs more than its roots plus the
/// pool, and a single root runs as many as the engine allows it.
/// </summary>
/// <remarks>
/// A grant is held from the moment a transfer opens until its revision is disposed, which covers the bytes moving and
/// the commit. A transfer that never progresses is abandoned by the stall watch, and the engine's disposal of its
/// revision then releases the grant.
/// </remarks>
public sealed class TransferBudget
{
    /// <summary>The transfers shared among all roots beyond each root's first, which with it make the engine's four for one root.</summary>
    public const int Shared = 3;

    private readonly object _gate = new();
    private readonly Dictionary<int, int> _held = [];
    private readonly LinkedList<(int RootId, TaskCompletionSource<Lease> Granted)> _waiting = new();

    /// <summary>The transfers under way, for inspection.</summary>
    public int InUse
    {
        get
        {
            lock (_gate)
            {
                return _held.Values.Sum();
            }
        }
    }

    /// <summary>Waits until the root may start a transfer, and returns the grant to dispose when the transfer ends.</summary>
    public async Task<IDisposable> AcquireAsync(int rootId, CancellationToken cancellationToken)
    {
        TaskCompletionSource<Lease> granted;
        LinkedListNode<(int, TaskCompletionSource<Lease>)> place;
        lock (_gate)
        {
            if (Grantable(rootId, ahead: _waiting.Count > 0))
            {
                return Grant(rootId);
            }

            granted = new TaskCompletionSource<Lease>(TaskCreationOptions.RunContinuationsAsynchronously);
            place = _waiting.AddLast((rootId, granted));
        }

        using (cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (place.List is not null)
                {
                    _waiting.Remove(place);
                    granted.TrySetCanceled(cancellationToken);
                }
            }
        }))
        {
            return await granted.Task.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the root may start a transfer now: its first is always granted, and a further one only while the pool
    /// has room and, when others are already waiting, never ahead of them.
    /// </summary>
    private bool Grantable(int rootId, bool ahead) =>
        _held.GetValueOrDefault(rootId) == 0 || (!ahead && _held.Values.Sum(held => Math.Max(0, held - 1)) < Shared);

    private Lease Grant(int rootId)
    {
        _held[rootId] = _held.GetValueOrDefault(rootId) + 1;
        return new Lease(this, rootId);
    }

    private void Release(int rootId)
    {
        lock (_gate)
        {
            if (--_held[rootId] == 0)
            {
                _held.Remove(rootId);
            }

            // Waiters are granted in the order they asked; one whose root has nothing under way goes at once.
            var waiter = _waiting.First;
            var poolQueued = false;
            while (waiter is not null)
            {
                var next = waiter.Next;
                var (waiting, granted) = waiter.Value;
                if (Grantable(waiting, ahead: poolQueued))
                {
                    _waiting.Remove(waiter);
                    granted.TrySetResult(Grant(waiting));
                }
                else
                {
                    poolQueued = true;
                }

                waiter = next;
            }
        }
    }

    private sealed class Lease(TransferBudget budget, int rootId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                budget.Release(rootId);
            }
        }
    }
}

/// <summary>
/// Draws every content transfer of one root's remote client from the account's <see cref="TransferBudget"/>: an
/// upload from when it opens, a download from when it opens for reading, each until its revision is disposed.
/// </summary>
public sealed class BudgetedTransfers(IFileSystemClient<string> origin, TransferBudget budget, int rootId)
    : FileSystemClientDecoratorBase<string>(origin)
{
    public override async Task<IDestinationRevision<string>> CreateFileAsync(
        NodeInfo<string> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Proton.Drive.Shared.IO.Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        var grant = await budget.AcquireAsync(rootId, cancellationToken).ConfigureAwait(false);
        try
        {
            return new BudgetedDestination(await base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false), grant);
        }
        catch
        {
            grant.Dispose();
            throw;
        }
    }

    public override async Task<IDestinationRevision<string>> CreateRevisionAsync(
        NodeInfo<string> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Proton.Drive.Shared.IO.Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        var grant = await budget.AcquireAsync(rootId, cancellationToken).ConfigureAwait(false);
        try
        {
            return new BudgetedDestination(await base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false), grant);
        }
        catch
        {
            grant.Dispose();
            throw;
        }
    }

    public override async Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        var grant = await budget.AcquireAsync(rootId, cancellationToken).ConfigureAwait(false);
        try
        {
            return new BudgetedSource(await base.OpenFileForReadingAsync(info, cancellationToken).ConfigureAwait(false), grant);
        }
        catch
        {
            grant.Dispose();
            throw;
        }
    }

    private sealed class BudgetedDestination(IDestinationRevision<string> origin, IDisposable grant) : DelegatingDestinationRevision<string>(origin)
    {
        public override async ValueTask DisposeAsync()
        {
            try
            {
                await base.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                grant.Dispose();
            }
        }
    }

    private sealed class BudgetedSource(ISourceRevision origin, IDisposable grant) : ISourceRevision
    {
        public long Size => origin.Size;

        public bool CanGetContentStream => origin.CanGetContentStream;

        public CancellationToken AbortionToken => origin.AbortionToken;

        public DateTime CreationTimeUtc => origin.CreationTimeUtc;

        public DateTime LastWriteTimeUtc => origin.LastWriteTimeUtc;

        public Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken) => origin.GetContentChecksumAsync(cancellationToken);

        public Stream GetContentStream() => origin.GetContentStream();

        public Task CheckReadabilityAsync(CancellationToken cancellationToken) => origin.CheckReadabilityAsync(cancellationToken);

        public Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken) => origin.CopyContentToAsync(destination, cancellationToken);

        public bool TryGetFileHasChanged(out bool hasChanged) => origin.TryGetFileHasChanged(out hasChanged);

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            origin.TryGetThumbnailAsync(numberOfPixelsOnLargestSide, maxNumberOfBytes, cancellationToken);

        public Task<FileMetadata?> GetMetadataAsync() => origin.GetMetadataAsync();

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) => origin.GetPhotoTagsAsync(cancellationToken);

        public void Dispose()
        {
            try
            {
                origin.Dispose();
            }
            finally
            {
                grant.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await origin.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                grant.Dispose();
            }
        }
    }
}
