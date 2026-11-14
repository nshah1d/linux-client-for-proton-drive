using System.Net;
using DriveLinux.Local;
using DriveLinux.Sync;

namespace DriveLinux.Service.Remote;

/// <summary>
/// Bounds every response the SDK reads from Proton to <see cref="MaxResponseBytes"/>, so a response that never ends, or
/// that announces more than any answer of Proton's holds, fails its own request instead of filling the service's memory;
/// and holds every storage transfer to the service's bandwidth limits.
/// </summary>
/// <remarks>
/// <para>
/// The SDK copies each storage block through hashing and decryption into memory before anything compares it with the
/// block's size, so a block that never ended would grow until the service's memory ceiling killed it, stopping every
/// root. Proton's blocks hold 4 MiB and its other answers far less, so the bound leaves every legitimate response room
/// while a failed request costs at most the bound for each attempt the SDK makes.
/// </para>
/// <para>
/// The SDK places this handler outside its resilience and authorisation handlers and its pinned connection, which stay
/// exactly as they are, and the content it bounds is read after decompression, so a compressed answer is bounded by
/// what it expands to. A handler the tests put in front of Proton runs inside it, so whatever answers is bounded too.
/// </para>
/// <para>
/// The SDK takes one handler of the client's, so the bandwidth limits are applied here too: an upload's body is written
/// at the upload limit and a download's body read at the download limit, by <see cref="ShapedTransfers"/>. Shaping the
/// bodies inside the request, rather than spacing requests apart, keeps a block from crossing the link at full speed.
/// </para>
/// </remarks>
/// <param name="front">
/// A handler placed before Proton, with the pipeline behind this one as its own inner handler, which may answer in
/// Proton's place, as a test's does; null sends every request straight on.
/// </param>
/// <param name="limits">The limits to hold transfers to; the process's own unless given.</param>
internal sealed class ResponseBound(DelegatingHandler? front = null, BandwidthLimits? limits = null) : DelegatingHandler
{
    /// <summary>The most bytes one response may carry, four times a storage block.</summary>
    public const long MaxResponseBytes = 16L * 1024 * 1024;

    private readonly Lock _gate = new();
    private HttpMessageInvoker? _front;

    private readonly BandwidthLimits _limits = limits ?? BandwidthLimits.Process;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ShapedTransfers.Shape(request, _limits);
        var response = front is null
            ? await base.SendAsync(request, cancellationToken).ConfigureAwait(false)
            : await Front().SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is > MaxResponseBytes and var announced)
        {
            response.Dispose();
            throw new HttpRequestException($"Proton Drive announced a {announced}-byte reply, above the {MaxResponseBytes}-byte safety limit");
        }

        response.Content = new BoundedContent(response.Content, ShapedTransfers.IsDownload(request) ? _limits.Download : null);
        return response;
    }

    /// <summary>The handler in front of Proton, joined to the SDK's pipeline the first time it is used, once that pipeline has given this handler its inner one.</summary>
    private HttpMessageInvoker Front()
    {
        lock (_gate)
        {
            if (_front is null)
            {
                front!.InnerHandler = InnerHandler ?? throw new InvalidOperationException("The bound was used before a pipeline gave it the handler behind it");
                _front = new HttpMessageInvoker(front, disposeHandler: false);
            }

            return _front;
        }
    }

    /// <summary>A response's content with every read of it counted against the bound, and a download's read at its limit.</summary>
    private sealed class BoundedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly RateLimit? _limit;

        public BoundedContent(HttpContent inner, RateLimit? limit)
        {
            _inner = inner;
            _limit = limit;
            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new BoundedStream(_limit is null ? read : new ShapedReadStream(read, _limit));
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var source = await CreateContentReadStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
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

    /// <summary>A read-only stream that fails once more than the bound has been read from it.</summary>
    private sealed class BoundedStream(Stream inner) : ReadOnlyStream
    {
        private long _read;

        public override long Length => throw new NotSupportedException();

        protected override long ReadPosition => _read;

        public override int Read(byte[] buffer, int offset, int count) => Counted(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Counted(inner.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Counted(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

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

        private int Counted(int read)
        {
            _read += read;
            return _read > MaxResponseBytes
                ? throw new IOException($"Proton Drive sent more than {MaxResponseBytes} bytes in one reply. The request was stopped")
                : read;
        }
    }
}
