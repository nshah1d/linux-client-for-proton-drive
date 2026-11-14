using System.Diagnostics;
using System.Net;
using DriveLinux.Service.Remote;
using DriveLinux.Sync;
using Proton.Sdk.Api.Http;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// Storage transfers move at the service's bandwidth limits inside each request, and ordinary API calls are never held
/// back.
/// </summary>
public sealed class BandwidthTests
{
    private const int Body = 1024 * 1024;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// An upload's body reaches the connection at the upload limit: a mebibyte at four a second takes at least the
    /// fifteen turns after its first piece, and arrives intact.
    /// </summary>
    [Fact]
    public async Task AnUploadIsWrittenAtTheUploadLimit()
    {
        var limits = new BandwidthLimits(TimeProvider.System);
        limits.Upload.BytesPerSecond = 4 * Body;
        var received = new Receiving(() => new ByteArrayContent([]));
        using var client = new HttpClient(new ResponseBound(limits: limits) { InnerHandler = received });
        var body = Content();

        var elapsed = await TimedAsync(() => client.SendAsync(Request(HttpRequestType.StorageUpload, new ByteArrayContent(body)), Cancel));

        Assert.True(elapsed >= TimeSpan.FromSeconds(0.2), $"took {elapsed}");
        Assert.Equal(body, received.Body);
        Assert.Equal(Body, received.AnnouncedLength);
    }

    /// <summary>A download's body is read at the download limit and arrives intact.</summary>
    [Fact]
    public async Task ADownloadIsReadAtTheDownloadLimit()
    {
        var limits = new BandwidthLimits(TimeProvider.System);
        limits.Download.BytesPerSecond = 4 * Body;
        var body = Content();
        using var client = new HttpClient(new ResponseBound(limits: limits) { InnerHandler = new Answering(() => new ByteArrayContent(body)) });

        byte[]? read = null;
        var elapsed = await TimedAsync(async () =>
        {
            using var response = await client.SendAsync(Request(HttpRequestType.StorageDownload, null), HttpCompletionOption.ResponseHeadersRead, Cancel);
            read = await response.Content.ReadAsByteArrayAsync(Cancel);
        });

        Assert.True(elapsed >= TimeSpan.FromSeconds(0.2), $"took {elapsed}");
        Assert.Equal(body, read);
    }

    /// <summary>
    /// A download whose body arrives in short reads, as a connection returns one TLS record at a time, still moves at its
    /// limit: a mebibyte at four a second, read four kibibytes at a time, takes at least the limit's time and well under
    /// the four seconds it would take if each short read were charged a whole piece.
    /// </summary>
    [Fact]
    public async Task ADownloadReadInShortReadsMovesAtItsLimit()
    {
        var limits = new BandwidthLimits(TimeProvider.System);
        limits.Download.BytesPerSecond = 4 * Body;
        var body = Content();
        using var client = new HttpClient(new ResponseBound(limits: limits) { InnerHandler = new Answering(() => new StreamContent(new ShortReads(body, 4 * 1024))) });

        byte[]? read = null;
        var elapsed = await TimedAsync(async () =>
        {
            using var response = await client.SendAsync(Request(HttpRequestType.StorageDownload, null), HttpCompletionOption.ResponseHeadersRead, Cancel);
            read = await response.Content.ReadAsByteArrayAsync(Cancel);
        });

        Assert.True(elapsed >= TimeSpan.FromSeconds(0.2) && elapsed < TimeSpan.FromSeconds(1.5), $"took {elapsed}");
        Assert.Equal(body, read);
    }

    /// <summary>
    /// An ordinary API call is never shaped: at the lowest limit a mebibyte would take four seconds, and it is read at
    /// once.
    /// </summary>
    [Fact]
    public async Task AnApiCallIsNotHeldBack()
    {
        var limits = new BandwidthLimits(TimeProvider.System);
        limits.Upload.BytesPerSecond = BandwidthLimits.Floor;
        limits.Download.BytesPerSecond = BandwidthLimits.Floor;
        var body = Content();
        using var client = new HttpClient(new ResponseBound(limits: limits) { InnerHandler = new Receiving(() => new ByteArrayContent(body)) });

        var elapsed = await TimedAsync(async () =>
        {
            using var response = await client.SendAsync(Request(HttpRequestType.RegularApi, new ByteArrayContent(body)), Cancel);
            await response.Content.ReadAsByteArrayAsync(Cancel);
        });

        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"took {elapsed}");
    }

    /// <summary>A limit lowered while a download is under way applies to the rest of it.</summary>
    [Fact]
    public async Task ALimitSetDuringADownloadAppliesToTheRestOfIt()
    {
        var limits = new BandwidthLimits(TimeProvider.System);
        var body = Content();
        using var client = new HttpClient(new ResponseBound(limits: limits) { InnerHandler = new Answering(() => new ByteArrayContent(body)) });
        using var response = await client.SendAsync(Request(HttpRequestType.StorageDownload, null), HttpCompletionOption.ResponseHeadersRead, Cancel);
        await using var stream = await response.Content.ReadAsStreamAsync(Cancel);
        var first = new byte[RateLimit.Piece];
        await stream.ReadExactlyAsync(first, Cancel);

        limits.Download.BytesPerSecond = 4 * Body;
        var elapsed = await TimedAsync(() => stream.CopyToAsync(Stream.Null, Cancel));

        Assert.True(elapsed >= TimeSpan.FromSeconds(0.15), $"took {elapsed}");
    }

    private static byte[] Content()
    {
        var body = new byte[Body];
        new Random(7).NextBytes(body);
        return body;
    }

    private static HttpRequestMessage Request(HttpRequestType type, HttpContent? content)
    {
        var request = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, "https://proton.invalid/storage") { Content = content };
        request.SetRequestType(type);
        return request;
    }

    private static async Task<TimeSpan> TimedAsync(Func<Task> work)
    {
        var clock = Stopwatch.StartNew();
        await work();
        return clock.Elapsed;
    }

    /// <summary>A body that returns at most a set number of bytes from each read, as a connection does.</summary>
    private sealed class ShortReads(byte[] body, int most) : MemoryStream(body)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, most));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, most)], cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, most), cancellationToken);
    }

    /// <summary>Answers every request with the content it is given, as a test's Proton does.</summary>
    private sealed class Answering(Func<HttpContent> content) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content(), RequestMessage = request });
    }

    /// <summary>
    /// Reads every request's body as a connection would, keeping what it received and the length announced, and answers
    /// with the content it is given.
    /// </summary>
    private sealed class Receiving(Func<HttpContent> answer) : DelegatingHandler
    {
        public byte[] Body { get; private set; } = [];

        public long? AnnouncedLength { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AnnouncedLength = request.Content!.Headers.ContentLength;
            using var memory = new MemoryStream();
            await request.Content.CopyToAsync(memory, cancellationToken);
            Body = memory.ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = answer(), RequestMessage = request };
        }
    }
}
