using System.Net;
using DriveLinux.Local;
using DriveLinux.Sync;
using Proton.Sdk.Api.Http;

namespace DriveLinux.Service.Remote;

/// <summary>
/// Holds Proton's storage requests to the service's bandwidth limits: an upload's body is written to the connection at
/// the upload limit, and a download's body is read from it at the download limit.
/// </summary>
/// <remarks>
/// Every storage request is shaped whether a limit is set or not, so a limit set while a block moves applies to the rest
/// of that block; with no limit each piece passes at once. Only requests the SDK marks as storage transfers are shaped.
/// </remarks>
internal static class ShapedTransfers
{
    /// <summary>Puts an upload's body behind the upload limit; any other request is returned as it is.</summary>
    public static void Shape(HttpRequestMessage request, BandwidthLimits limits)
    {
        if (request.GetRequestType() is HttpRequestType.StorageUpload or HttpRequestType.SmallUpload && request.Content is { } content)
        {
            request.Content = new ShapedContent(content, limits.Upload);
        }
    }

    /// <summary>Whether a request's response body is a download to read at the download limit.</summary>
    public static bool IsDownload(HttpRequestMessage request) => request.GetRequestType() is HttpRequestType.StorageDownload;

    /// <summary>A request body written to the connection one piece at a time, each piece waiting its turn.</summary>
    private sealed class ShapedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly RateLimit _limit;

        public ShapedContent(HttpContent inner, RateLimit limit)
        {
            _inner = inner;
            _limit = limit;
            // Read first, so a length the body can compute is among the headers copied.
            var length = inner.Headers.ContentLength;
            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            Headers.ContentLength = length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var shaped = new ShapedWriteStream(stream, _limit);
            await _inner.CopyToAsync(shaped, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            // The headers were copied from the body, length included, so the length announced is the body's own.
            length = Headers.ContentLength ?? 0;
            return Headers.ContentLength is not null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>A write-only view of the connection that passes each write on in pieces, each after its turn.</summary>
    private sealed class ShapedWriteStream(Stream inner, RateLimit limit) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (!buffer.IsEmpty)
            {
                var piece = buffer[..Math.Min(buffer.Length, RateLimit.Piece)];
                await limit.WaitAsync(piece.Length, cancellationToken).ConfigureAwait(false);
                await inner.WriteAsync(piece, cancellationToken).ConfigureAwait(false);
                buffer = buffer[piece.Length..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>
/// A response body read in pieces of at most <see cref="RateLimit.Piece"/> bytes, each read's bytes waiting their turn
/// once they arrive. A read from the connection returns what has arrived, often a single TLS record and far less than
/// was asked for, so the turn is taken for the bytes read: taken for the bytes asked, each short read would pay for a
/// whole piece and hold the download to a fraction of its limit.
/// </summary>
internal sealed class ShapedReadStream(Stream inner, RateLimit limit) : ReadOnlyStream
{
    public override long Length => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, RateLimit.Piece)], cancellationToken).ConfigureAwait(false);
        await limit.WaitAsync(read, cancellationToken).ConfigureAwait(false);
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
