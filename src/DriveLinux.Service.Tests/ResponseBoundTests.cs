using System.Net;
using DriveLinux.Service.Remote;
using DriveLinux.Service.Sessions;
using Proton.Sdk.Caching;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>Every response the SDK reads from Proton is bounded, so one that never ends fails its request instead of filling memory.</summary>
public sealed class ResponseBoundTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A response within the bound is read whole.</summary>
    [Fact]
    public async Task AResponseWithinTheBoundIsReadWhole()
    {
        var body = new byte[4 * 1024 * 1024 + 4096];
        using var client = new HttpClient(new ResponseBound { InnerHandler = new Answering(() => new ByteArrayContent(body)) });

        using var response = await client.GetAsync("https://storage.invalid/block", HttpCompletionOption.ResponseHeadersRead, Cancel);
        var read = await response.Content.ReadAsByteArrayAsync(Cancel);

        Assert.Equal(body.Length, read.Length);
    }

    /// <summary>A response that never ends fails once the bound is passed, having read little more than the bound.</summary>
    [Fact]
    public async Task AResponseThatNeverEndsFailsAtTheBound()
    {
        using var endless = new Endless();
        using var client = new HttpClient(new ResponseBound { InnerHandler = new Answering(() => new StreamContent(endless)) });

        using var response = await client.GetAsync("https://storage.invalid/block", HttpCompletionOption.ResponseHeadersRead, Cancel);
        var stream = await response.Content.ReadAsStreamAsync(Cancel);

        var failure = await Assert.ThrowsAsync<IOException>(() => stream.CopyToAsync(Stream.Null, Cancel));
        Assert.Contains("more than", failure.Message, StringComparison.Ordinal);
        Assert.InRange(endless.Served, ResponseBound.MaxResponseBytes, ResponseBound.MaxResponseBytes + (1024 * 1024));
    }

    /// <summary>A response that announces more than the bound fails before any of it is read.</summary>
    [Fact]
    public async Task AResponseAnnouncedOverTheBoundFailsBeforeAnyIsRead()
    {
        using var endless = new Endless();
        using var client = new HttpClient(new ResponseBound
        {
            InnerHandler = new Answering(() => new StreamContent(endless) { Headers = { ContentLength = ResponseBound.MaxResponseBytes + 1 } }),
        });

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://storage.invalid/block", HttpCompletionOption.ResponseHeadersRead, Cancel));

        Assert.Equal(0, endless.Served);
    }

    /// <summary>
    /// The requests a resumed session sends pass through the bound, with whatever answers for Proton inside it, so the
    /// Drive client the service builds on that session reads no response past the bound.
    /// </summary>
    [Fact]
    public async Task ASessionsResponsesAreBounded()
    {
        using var endless = new Endless();
        var service = new ProtonAccountService(() => new Answering(() => new StreamContent(endless)));
        var stored = SessionContent.Fresh() with { SessionId = "session", AccessToken = "access", RefreshToken = "refresh", UserId = "user", Scopes = ["full"] };
        using var cache = new InMemoryCacheRepository();
        var session = service.ResumeApiSession(stored, cache);
        using var client = session.CreateHttpClientFactory(session.AccountBaseUrl).CreateClient();

        using var response = await client.GetAsync("https://drive-api.proton.me/core/v4/users", HttpCompletionOption.ResponseHeadersRead, Cancel);
        var stream = await response.Content.ReadAsStreamAsync(Cancel);

        await Assert.ThrowsAsync<IOException>(() => stream.CopyToAsync(Stream.Null, Cancel));
        Assert.InRange(endless.Served, ResponseBound.MaxResponseBytes, ResponseBound.MaxResponseBytes + (1024 * 1024));
    }

    /// <summary>
    /// The sign-in's own requests, made before any session exists, pass through the same bound: a fork answer that never
    /// ends fails the sign-in having read no more than the bound.
    /// </summary>
    [Fact]
    public async Task ASignInsResponsesAreBounded()
    {
        using var endless = new Endless(ceiling: 4 * ResponseBound.MaxResponseBytes);
        var service = new ProtonAccountService(() => new Answering(() => new StreamContent(endless)));

        await Assert.ThrowsAnyAsync<Exception>(() => service.BeginBrowserSignInAsync(Cancel));

        Assert.InRange(endless.Served, ResponseBound.MaxResponseBytes, ResponseBound.MaxResponseBytes + (1024 * 1024));
    }

    /// <summary>Answers every request itself with the content it is given, as a test's Proton does.</summary>
    private sealed class Answering(Func<HttpContent> content) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content(), RequestMessage = request });
    }

    /// <summary>
    /// A body that never ends, counting what it has served; given a ceiling, a read past it fails, so a reader the bound
    /// does not stop fails at the ceiling rather than reading without end.
    /// </summary>
    private sealed class Endless(long? ceiling = null) : Stream
    {
        public long Served { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => Served;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Served >= ceiling)
            {
                throw new IOException("The body was read past the ceiling the test set");
            }

            Served += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
