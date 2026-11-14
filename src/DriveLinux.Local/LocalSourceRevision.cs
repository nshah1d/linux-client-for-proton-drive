using System.Security.Cryptography;
using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;

namespace DriveLinux.Local;

/// <summary>Content read from a local file that can tell whether the file still holds what was opened for the read.</summary>
public interface ISourceContent
{
    /// <summary>
    /// Gets whether the file is still exactly as it was opened: the same size, modification time and status change time,
    /// with the root still reached through the mount the read began on.
    /// </summary>
    bool StillAsOpened { get; }
}

/// <summary>
/// A local file opened for upload. The handle stays on the object that was verified, so a rename or replacement of the
/// path during the upload cannot redirect the read. The digest the engine asks for before the transfer becomes the
/// file's content baseline when the file did not change while it was read.
/// </summary>
/// <param name="handle">The handle on the verified file, which every read of the upload goes through.</param>
/// <param name="stat">The file's status when it was opened, which the upload's size is taken from and later checks compare with.</param>
/// <param name="content">The root's content tracker, which takes the digest as the file's baseline when the file did not change while it was read.</param>
/// <param name="identity">The file's local identity, which its baseline is kept under.</param>
/// <param name="onPinnedMount">Whether the root is still reached through the mount the upload began on.</param>
internal sealed class LocalSourceRevision(SafeFileHandle handle, StatxBuffer stat, ContentTracker content, long identity, Func<bool> onPinnedMount) : ISourceRevision
{
    public long Size { get; } = (long)stat.Size;

    public bool CanGetContentStream => true;

    public CancellationToken AbortionToken => CancellationToken.None;

    public DateTime CreationTimeUtc => stat.CreatedUtc;

    public DateTime LastWriteTimeUtc => stat.ModifiedUtc;

    public async Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken)
    {
        await using var stream = new HandleStream(handle, writable: false);
        var digest = await Sha1.OfAsync(stream, cancellationToken).ConfigureAwait(false);
        content.Record(identity, stat, Linux.Stat(handle), digest);
        return new FileContentChecksum { Sha1 = digest };
    }

    /// <summary>
    /// Returns a stream from the start of the file that leaves the handle open when disposed and can tell whether the file
    /// changed since it was opened, so whatever sends it can withhold content read across a change.
    /// </summary>
    public Stream GetContentStream() => new SourceContentStream(new HandleStream(handle, writable: false), StillAsOpened);

    public Task CheckReadabilityAsync(CancellationToken cancellationToken)
    {
        RandomAccess.Read(handle, new byte[1], fileOffset: 0);
        return Task.CompletedTask;
    }

    public async Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken)
    {
        await using var source = GetContentStream();
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reports the file changed when its size, modification time or status change time moved since it was opened, or
    /// when the root's mount changed while it was read, so the engine does not commit content read across that change.
    /// </summary>
    public bool TryGetFileHasChanged(out bool hasChanged)
    {
        hasChanged = !StillAsOpened();
        return true;
    }

    private bool StillAsOpened() => Linux.Stat(handle).Version == stat.Version && onPinnedMount();

    public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
        Task.FromResult<ReadOnlyMemory<byte>?>(null);

    public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

    public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());

    public void Dispose() => handle.Dispose();

    public ValueTask DisposeAsync()
    {
        handle.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A local file's content for upload, read sequentially, which reports whether the file still holds what was opened.</summary>
internal sealed class SourceContentStream(Stream inner, Func<bool> stillAsOpened) : ReadOnlyStream, ISourceContent
{
    public bool StillAsOpened => stillAsOpened();

    public override long Length => inner.Length;

    protected override long ReadPosition => inner.Position;

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer) => inner.Read(buffer);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>SHA-1 of file content, the digest Proton records for every revision and compares on download.</summary>
internal static class Sha1
{
    public static async Task<ReadOnlyMemory<byte>> OfAsync(Stream content, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = new byte[256 * 1024];
        int read;
        while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            WorkLedger.Count(WorkKind.BytesHashed, read);
        }

        return hash.GetHashAndReset();
    }

    public static ReadOnlyMemory<byte> Of(SafeFileHandle handle)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = new byte[256 * 1024];
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(handle, buffer, offset)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            offset += read;
            WorkLedger.Count(WorkKind.BytesRead, read);
            WorkLedger.Count(WorkKind.BytesHashed, read);
        }

        return hash.GetHashAndReset();
    }
}
