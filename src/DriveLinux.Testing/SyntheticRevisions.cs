using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;

namespace DriveLinux.Testing;

/// <summary>
/// A readable snapshot of one file revision, offering no thumbnail, metadata or photo tags. Given a failure, copying its
/// content writes half the bytes and then raises it, as a transfer cut off part-way does.
/// </summary>
public sealed class SyntheticSourceRevision(byte[] content, DateTime lastWriteTimeUtc, bool canGetContentStream, Func<Exception>? failPartway = null) : ISourceRevision
{
    public long Size => content.LongLength;

    public bool CanGetContentStream => canGetContentStream;

    public CancellationToken AbortionToken => CancellationToken.None;

    public DateTime CreationTimeUtc => lastWriteTimeUtc;

    public DateTime LastWriteTimeUtc => lastWriteTimeUtc;

    public Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new FileContentChecksum { Sha1 = Sha1.Of(content), Sha1Verified = true });

    public Stream GetContentStream() =>
        canGetContentStream ? new MemoryStream(content, writable: false) : throw new NotSupportedException("Remote revisions expose no content stream.");

    public Task CheckReadabilityAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken)
    {
        if (failPartway is null)
        {
            await destination.WriteAsync(content, cancellationToken).ConfigureAwait(false);
            return;
        }

        await destination.WriteAsync(content.AsMemory(0, content.Length / 2), cancellationToken).ConfigureAwait(false);
        throw failPartway();
    }

    public bool TryGetFileHasChanged(out bool hasChanged)
    {
        hasChanged = false;
        return true;
    }

    public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
        Task.FromResult<ReadOnlyMemory<byte>?>(null);

    public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

    public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());

    public void Dispose()
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A revision that sends nothing: the commit returns the node as it is, and the replica is not written.</summary>
public sealed class SyntheticUnchangedRevision<TId>(NodeInfo<TId> node) : IDestinationRevision<TId>
    where TId : IEquatable<TId>
{
    public NodeInfo<TId> FileInfo => node;

    public NodeInfo<TId> BackupInfo { get; set; } = NodeInfo<TId>.Empty();

    public bool ImmediateHydrationRequired => false;

    public bool ChecksumVerificationEnabled => false;

    public bool CanGetContentStream => false;

    public Stream GetContentStream() => throw new NotSupportedException("An unchanged revision takes no content.");

    public Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<NodeInfo<TId>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => Task.FromResult(node);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// A pending write that buffers content and commits it through <c>commit</c>: when finished, as the local adapter
/// publishes a download, or as soon as the content is written, as the SDK's uploader commits a revision during the
/// transfer itself. Either way an abandoned transfer before that point leaves the replica unchanged.
/// </summary>
public sealed class SyntheticDestinationRevision<TId>(
    NodeInfo<TId> fileInfo,
    bool checksumVerificationEnabled,
    bool canGetContentStream,
    Func<byte[], NodeInfo<TId>> commit,
    bool commitsOnWrite = false) : IDestinationRevision<TId>
    where TId : IEquatable<TId>
{
    private readonly MemoryStream _buffer = new();
    private NodeInfo<TId>? _committed;

    public NodeInfo<TId> FileInfo => _committed ?? fileInfo;

    public NodeInfo<TId> BackupInfo { get; set; } = NodeInfo<TId>.Empty();

    public bool ImmediateHydrationRequired => true;

    public bool ChecksumVerificationEnabled => checksumVerificationEnabled;

    public bool CanGetContentStream => canGetContentStream;

    public Stream GetContentStream() =>
        canGetContentStream ? _buffer : throw new NotSupportedException("Remote destinations accept content through WriteContentAsync.");

    public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        await source.CopyToAsync(_buffer, cancellationToken).ConfigureAwait(false);
        VerifyChecksum(expectedChecksum);
        if (commitsOnWrite)
        {
            _committed = commit(_buffer.ToArray());
        }
    }

    public Task<NodeInfo<TId>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        if (commitsOnWrite)
        {
            return _committed is { } committed
                ? Task.FromResult(committed)
                : Task.FromException<NodeInfo<TId>>(new InvalidOperationException("No content was written, so nothing was committed"));
        }

        VerifyChecksum(expectedChecksum);
        return Task.FromResult(commit(_buffer.ToArray()));
    }

    public ValueTask DisposeAsync() => _buffer.DisposeAsync();

    private void VerifyChecksum(FileContentChecksum expectedChecksum)
    {
        if (!checksumVerificationEnabled || expectedChecksum.Sha1 is not { } expected)
        {
            return;
        }

        if (!Sha1.Of(_buffer.ToArray()).AsSpan().SequenceEqual(expected.Span))
        {
            throw new FileSystemClientException<TId>("Synthetic checksum mismatch", FileSystemErrorCode.IntegrityFailure, FileInfo.Id);
        }
    }
}

/// <summary>SHA-1 of content, the digest Proton records for every revision.</summary>
public static class Sha1
{
    public static byte[] Of(byte[] content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(content);
        return hash.GetHashAndReset();
    }
}
