using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>
/// A destination revision that passes every member to the revision it wraps, so a wrapper states only what it changes:
/// whether checksums are verified, the content write, the commit or the disposal.
/// </summary>
internal abstract class DelegatingDestinationRevision<TId>(IDestinationRevision<TId> inner) : IDestinationRevision<TId>
    where TId : IEquatable<TId>
{
    /// <summary>Gets the revision every member passes to.</summary>
    protected IDestinationRevision<TId> Inner => inner;

    public NodeInfo<TId> FileInfo => inner.FileInfo;

    public NodeInfo<TId> BackupInfo
    {
        get => inner.BackupInfo;
        set => inner.BackupInfo = value;
    }

    public bool ImmediateHydrationRequired => inner.ImmediateHydrationRequired;

    public virtual bool ChecksumVerificationEnabled => inner.ChecksumVerificationEnabled;

    public bool CanGetContentStream => inner.CanGetContentStream;

    public Stream GetContentStream() => inner.GetContentStream();

    public virtual Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken) =>
        inner.WriteContentAsync(source, expectedChecksum, cancellationToken);

    public virtual Task<NodeInfo<TId>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken) =>
        inner.FinishAsync(expectedChecksum, cancellationToken);

    public virtual ValueTask DisposeAsync() => inner.DisposeAsync();
}
