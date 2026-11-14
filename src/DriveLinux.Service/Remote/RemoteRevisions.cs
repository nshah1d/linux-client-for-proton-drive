using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.Extensions;

namespace DriveLinux.Service.Remote;

/// <summary>
/// A file or revision being uploaded. The engine writes the content once, with the SHA-1 it expects; the SDK refuses
/// content whose digest differs. The result names the node and revision Proton committed, and carries no modification
/// time, as every remote file the adapter presents does.
/// </summary>
internal sealed class UploadRevision(IDriveUpload upload, NodeInfo<string> fileInfo, string? objectId) : IDestinationRevision<string>
{
    public NodeInfo<string> FileInfo { get; private set; } = fileInfo;

    public NodeInfo<string> BackupInfo { get; set; } = NodeInfo<string>.Empty();

    public bool ImmediateHydrationRequired => true;

    public bool ChecksumVerificationEnabled => true;

    public bool CanGetContentStream => false;

    public Stream GetContentStream() => throw new NotSupportedException("A remote upload is written from a stream, never handed one");

    public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        try
        {
            var (nodeUid, revisionUid) = await upload.SendAsync(source, expectedChecksum.Sha1, cancellationToken).ConfigureAwait(false);
            FileInfo = FileInfo.Copy().WithId(nodeUid).WithRevisionId(revisionUid);
        }
        catch (Exception exception) when (RemoteErrors.Maps(exception))
        {
            throw RemoteErrors.Map(exception, objectId);
        }
    }

    public Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => Task.FromResult(FileInfo);

    public ValueTask DisposeAsync() => upload.DisposeAsync();
}

/// <summary>
/// A revision that sends nothing, for a request the node already satisfies: the engine is given no content to copy, and
/// the commit returns the node as Proton holds it, at the revision it already has, at the size the engine holds for it.
/// </summary>
internal sealed class UnchangedRevision(NodeInfo<string> node) : IDestinationRevision<string>
{
    public NodeInfo<string> FileInfo => node;

    public NodeInfo<string> BackupInfo { get; set; } = NodeInfo<string>.Empty();

    public bool ImmediateHydrationRequired => false;

    public bool ChecksumVerificationEnabled => false;

    public bool CanGetContentStream => false;

    public Stream GetContentStream() => throw new NotSupportedException("An unchanged revision takes no content");

    public Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => Task.FromResult(node);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// A remote revision being read. Its size is the plain size its uploader claimed, or the size Proton stores when none
/// was claimed; its modification time is the claimed one, or the revision's creation time; its checksum is the claimed
/// SHA-1 with whether Proton holds it verified. Content that fails the SDK's verification is never delivered as good,
/// and neither is content of a revision whose content signature verifies when its length is not the size the revision
/// claims: the SDK checks each block, and the client checks that the blocks add up to the file that was signed for.
/// </summary>
internal sealed class DownloadRevision(IDriveDownload download, DriveRevision revision, string objectId) : ISourceRevision
{
    public long Size { get; } = revision.ClaimedSize ?? revision.StorageSize;

    public bool CanGetContentStream => false;

    public CancellationToken AbortionToken => CancellationToken.None;

    public DateTime CreationTimeUtc => revision.CreationTime;

    public DateTime LastWriteTimeUtc => revision.ClaimedModificationTime ?? revision.CreationTime;

    public Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken) =>
        Task.FromResult(revision.ClaimedSha1 is { Length: SHA1.HashSizeInBytes } sha1
            ? new FileContentChecksum { Sha1 = sha1, Sha1Verified = revision.Sha1Verified }
            : FileContentChecksum.Empty);

    public Stream GetContentStream() => throw new NotSupportedException("A remote revision is copied out, never handed over as a stream");

    public Task CheckReadabilityAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken)
    {
        var counted = new CountingStream(destination);
        try
        {
            await download.CopyToAsync(counted, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (RemoteErrors.Maps(exception))
        {
            throw RemoteErrors.Map(exception, objectId);
        }

        if (revision is { ContentAuthorship: Authorship.Verified, ClaimedSize: { } claimed } && counted.Written != claimed)
        {
            throw new FileSystemClientException<string>(
                $"The downloaded file was {counted.Written} bytes, but its signed size is {claimed}. The file wasn't delivered",
                FileSystemErrorCode.IntegrityFailure,
                objectId);
        }
    }

    public bool TryGetFileHasChanged(out bool hasChanged)
    {
        hasChanged = false;
        return false;
    }

    public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
        Task.FromResult<ReadOnlyMemory<byte>?>(null);

    public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

    public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());

    public void Dispose() => download.DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync() => download.DisposeAsync();
}

/// <summary>Passes writes through to another stream, counting the bytes, and never disposes it.</summary>
internal sealed class CountingStream(Stream inner) : Stream
{
    public long Written { get; private set; }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => Written;
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        inner.Write(buffer, offset, count);
        Written += count;
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        inner.Write(buffer);
        Written += buffer.Length;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        Written += buffer.Length;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
}
