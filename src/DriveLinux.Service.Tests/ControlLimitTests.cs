using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Service.Control;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// What one control connection can cost the service is bounded. A line is measured in bytes while it is read and
/// refused at the limit, text that is not UTF-8 is refused, connections are capped, a connection that idles, sends a
/// line too slowly or does not read its answers is closed, and disposal waits for every connection.
/// </summary>
public sealed class ControlLimitTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// An unterminated line far longer than the limit. The server refuses it once it passes the limit and closes the
    /// connection, so the caller cannot send more than the limit and what the sockets buffer.
    /// </summary>
    [Fact]
    public async Task UnterminatedLineIsRefusedOnceItPassesTheLimit()
    {
        using var place = new Place();
        await using var server = Start(place, new EchoHandler(), new ControlLimits(4, Long, Long, TimeSpan.FromSeconds(10)));
        using var socket = await ConnectAsync(place);
        var chunk = Encoding.ASCII.GetBytes(new string('x', 64 * 1024));
        long sent = 0;
        try
        {
            while (sent < 8L * ControlServer.MaxLineBytes)
            {
                sent += await socket.SendAsync(chunk, SocketFlags.None, Cancel);
            }
        }
        catch (SocketException)
        {
            // The server closed the connection, which is the bound being enforced.
        }

        Assert.True(sent < 2L * ControlServer.MaxLineBytes, $"The caller sent {sent} bytes of one line before the server stopped reading");
        var answer = Response(await ReadToEndAsync(socket));
        Assert.Equal("request_too_long", answer.Error!.Code);
    }

    /// <summary>
    /// The limit counts bytes, not characters: a line of exactly the limit in two-byte characters is served, and one
    /// byte more is refused.
    /// </summary>
    [Theory]
    [InlineData(0, ResultClass.Completed)]
    [InlineData(1, ResultClass.Refused)]
    public async Task MultibyteLineIsMeasuredInBytes(int beyond, ResultClass expected)
    {
        using var place = new Place();
        await using var server = Start(place, new EchoHandler(), new ControlLimits(4, Long, Long, TimeSpan.FromSeconds(10)));
        using var socket = await ConnectAsync(place);
        var line = LineOfBytes(ControlServer.MaxLineBytes + beyond);

        try
        {
            await socket.SendAsync(line, SocketFlags.None, Cancel);
            await socket.SendAsync("\n"u8.ToArray(), SocketFlags.None, Cancel);
        }
        catch (SocketException) when (expected == ResultClass.Refused)
        {
            // The server refuses the line once it passes the limit and closes the connection, so the rest of it may
            // meet a closed socket; the refusal it wrote first is still read below.
        }

        var answer = Response(await ReadLineAsync(socket));

        Assert.Equal(expected, answer.Class);
        if (expected == ResultClass.Refused)
        {
            Assert.Equal("request_too_long", answer.Error!.Code);
        }
    }

    /// <summary>A line holding bytes that are not UTF-8 is refused rather than read with replacements, and the connection stays usable.</summary>
    [Fact]
    public async Task InvalidUtf8IsRefusedAndTheConnectionStays()
    {
        using var place = new Place();
        await using var server = Start(place, new EchoHandler(), new ControlLimits(4, Long, Long, TimeSpan.FromSeconds(10)));
        using var socket = await ConnectAsync(place);

        byte[] notText = [.. Encoding.UTF8.GetBytes("""{"v":1,"id":"u","op":"version","args":{"pad":" """[..^1]), 0xFF, .. "\"}}\n"u8.ToArray()];
        await socket.SendAsync(notText, SocketFlags.None, Cancel);
        var refused = Response(await ReadLineAsync(socket));
        await socket.SendAsync("""{"v":1,"id":"after","op":"version"}"""u8.ToArray().Concat("\n"u8.ToArray()).ToArray(), SocketFlags.None, Cancel);
        var answered = Response(await ReadLineAsync(socket));

        Assert.Equal((ResultClass.Refused, "invalid_encoding"), (refused.Class, refused.Error!.Code));
        Assert.Equal((ResultClass.Completed, "after"), (answered.Class, answered.RequestId));
    }

    /// <summary>
    /// Beyond the cap a connection is refused with a typed error and closed, and once a served connection ends a new
    /// one is served.
    /// </summary>
    [Fact]
    public async Task ConnectionsBeyondTheCapAreRefused()
    {
        using var place = new Place();
        await using var server = Start(place, new EchoHandler(), new ControlLimits(4, Long, Long, TimeSpan.FromSeconds(10)));
        var served = new List<Socket>();
        for (var index = 0; index < 4; index++)
        {
            var socket = await ConnectAsync(place);
            served.Add(socket);
            Assert.Equal(ResultClass.Completed, (await AskAsync(socket, "version")).Class);
        }

        using (var beyond = await ConnectAsync(place))
        {
            var refused = Response(await ReadToEndAsync(beyond));
            Assert.Equal((ResultClass.Refused, "too_many_connections"), (refused.Class, refused.Error!.Code));
        }

        served[0].Dispose();
        await UntilAsync(() => server.OpenConnections == 3);
        using (var after = await ConnectAsync(place))
        {
            Assert.Equal(ResultClass.Completed, (await AskAsync(after, "version")).Class);
        }

        foreach (var socket in served)
        {
            socket.Dispose();
        }
    }

    /// <summary>A connection that sends nothing is closed at the idle deadline.</summary>
    [Fact]
    public async Task IdleConnectionIsClosedAtItsDeadline()
    {
        using var place = new Place();
        await using var server = Start(place, new EchoHandler(), new ControlLimits(4, TimeSpan.FromSeconds(1), Long, TimeSpan.FromSeconds(10)));
        using var socket = await ConnectAsync(place);

        var watch = Stopwatch.StartNew();
        Assert.Empty(await ReadToEndAsync(socket));

        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(10));
    }

    /// <summary>A line that starts and then stalls is closed at the line deadline, however long the idle deadline is.</summary>
    [Fact]
    public async Task SlowLineIsClosedAtItsDeadline()
    {
        using var place = new Place();
        await using var server = Start(place, new EchoHandler(), new ControlLimits(4, Long, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10)));
        using var socket = await ConnectAsync(place);

        await socket.SendAsync("""{"v":1,"id":"slow","""u8.ToArray(), SocketFlags.None, Cancel);
        var watch = Stopwatch.StartNew();
        Assert.Empty(await ReadToEndAsync(socket));

        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// A caller that sends requests and never reads its answers is closed at the write deadline once the socket's
    /// buffers fill, and another caller is answered meanwhile.
    /// </summary>
    [Fact]
    public async Task CallerThatDoesNotReadIsClosedWhileOthersAreServed()
    {
        using var place = new Place();
        await using var server = Start(place, new LargeHandler(), new ControlLimits(4, Long, Long, TimeSpan.FromSeconds(1)));
        using var stuck = await ConnectAsync(place);
        var request = Encoding.UTF8.GetBytes("""{"v":1,"id":"big","op":"large"}""" + "\n");
        var sending = Task.Run(async () =>
        {
            try
            {
                for (var index = 0; index < 400; index++)
                {
                    await stuck.SendAsync(request, SocketFlags.None, Cancel);
                }
            }
            catch (SocketException)
            {
                // The server closed the connection.
            }
        }, Cancel);

        using (var other = await ConnectAsync(place))
        {
            Assert.Equal(ResultClass.Completed, (await AskAsync(other, "version")).Class);
        }

        await UntilAsync(() => server.OpenConnections == 0);
        await sending.WaitAsync(Cancel);
    }

    /// <summary>
    /// Disposal cancels every connection's wait and its request, and returns only once every connection has ended, so
    /// nothing the server started outlives it.
    /// </summary>
    [Fact]
    public async Task DisposalWaitsForEveryConnection()
    {
        using var place = new Place();
        var server = Start(place, new WaitingHandler(), new ControlLimits(8, Long, Long, TimeSpan.FromSeconds(10)));
        var sockets = new List<Socket>();
        for (var index = 0; index < 3; index++)
        {
            sockets.Add(await ConnectAsync(place));
        }

        var waiting = await ConnectAsync(place);
        sockets.Add(waiting);
        await waiting.SendAsync("""{"v":1,"id":"wait","op":"wait"}"""u8.ToArray().Concat("\n"u8.ToArray()).ToArray(), SocketFlags.None, Cancel);
        await UntilAsync(() => server.OpenConnections == 4);

        var watch = Stopwatch.StartNew();
        await server.DisposeAsync();

        Assert.Equal(0, server.OpenConnections);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        foreach (var socket in sockets)
        {
            Assert.Empty(await ReadToEndAsync(socket));
            socket.Dispose();
        }
    }

    /// <summary>
    /// Accepts that fail while the service runs, as they do when the descriptor table is full, are retried: connections
    /// made once they ease are served, the run of failures is reported once, and disposal ends cleanly.
    /// </summary>
    [Fact]
    public async Task FailedAcceptsAreRetriedAndLaterConnectionsServed()
    {
        using var place = new Place();
        var server = new ControlServer(place.Socket("limits"), new EchoHandler(), new Redactor(), ControlTests.Geteuid(), new ControlLimits(4, Long, Long, TimeSpan.FromSeconds(10)));
        var failures = 3;
        var reported = 0;
        server.AcceptFailed += _ => Interlocked.Increment(ref reported);
        server.BeforeAccept = () => Interlocked.Decrement(ref failures) >= 0 ? new SocketException((int)SocketError.TooManyOpenSockets) : null;
        server.Start();

        using var socket = await ConnectAsync(place);
        Assert.Null((await AskAsync(socket, "version")).Error);
        Assert.True(failures < 0);
        Assert.Equal(1, reported);
        await server.DisposeAsync();
    }

    private static ControlServer Start(Place place, IControlHandler handler, ControlLimits limits)
    {
        var server = new ControlServer(place.Socket("limits"), handler, new Redactor(), ControlTests.Geteuid(), limits);
        server.Start();
        return server;
    }

    private static async Task<Socket> ConnectAsync(Place place)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(place.Socket("limits")), Cancel);
        return socket;
    }

    private static async Task<ControlResponse> AskAsync(Socket socket, string operation)
    {
        await socket.SendAsync(Encoding.UTF8.GetBytes($$"""{"v":1,"id":"{{operation}}","op":"{{operation}}"}""" + "\n"), SocketFlags.None, Cancel);
        return Response(await ReadLineAsync(socket));
    }

    /// <summary>A request line of exactly <paramref name="length"/> bytes, padded with two-byte characters, so it holds far fewer characters than bytes.</summary>
    private static byte[] LineOfBytes(int length)
    {
        var head = """{"v":1,"id":"m","op":"version","args":{"pad":" """[..^1];
        const string tail = "\"}}";
        var room = length - Encoding.UTF8.GetByteCount(head) - Encoding.UTF8.GetByteCount(tail);
        var pad = new string('é', room / 2) + new string('a', room % 2);
        var line = Encoding.UTF8.GetBytes(head + pad + tail);
        Assert.Equal(length, line.Length);
        return line;
    }

    /// <summary>Reads one response line, failing the test if none arrives within ten seconds.</summary>
    private static async Task<string> ReadLineAsync(Socket socket)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var line = new List<byte>();
        var one = new byte[1];
        while (await socket.ReceiveAsync(one, SocketFlags.None, deadline.Token) == 1 && one[0] != (byte)'\n')
        {
            line.Add(one[0]);
        }

        return Encoding.UTF8.GetString([.. line]);
    }

    /// <summary>Reads until the server closes the connection, failing the test if it has not within ten seconds.</summary>
    private static async Task<string> ReadToEndAsync(Socket socket)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var all = new List<byte>();
        var buffer = new byte[4096];
        int read;
        try
        {
            while ((read = await socket.ReceiveAsync(buffer, SocketFlags.None, deadline.Token)) > 0)
            {
                all.AddRange(buffer.AsSpan(0, read));
            }
        }
        catch (SocketException)
        {
            // A connection reset after the server's answer ends the read as a close does.
        }

        return Encoding.UTF8.GetString([.. all]).TrimEnd('\n');
    }

    private static ControlResponse Response(string line) => JsonSerializer.Deserialize<ControlResponse>(line, Protocol.Json)!;

    private static async Task UntilAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), "The condition did not hold within fifteen seconds");
            await Task.Delay(50, Cancel);
        }
    }

    private sealed class EchoHandler : IControlHandler
    {
        public Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ControlResponse(Protocol.Version, request.RequestId, ResultClass.Completed, new JsonObject { ["op"] = request.Operation }));
    }

    /// <summary>Answers every request with a quarter of a megabyte, so a caller that does not read fills the socket's buffers.</summary>
    private sealed class LargeHandler : IControlHandler
    {
        private static readonly string Payload = new('p', 256 * 1024);

        public Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ControlResponse(Protocol.Version, request.RequestId, ResultClass.Completed, new JsonObject { ["payload"] = request.Operation == "large" ? Payload : "small" }));
    }

    /// <summary>
    /// Waits until its request is cancelled, then takes half a second to unwind, as an operation still running when the
    /// service stops does; a disposal that returned before its connections ended would find this one still open.
    /// </summary>
    private sealed class WaitingHandler : IControlHandler
    {
        public async Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Thread.Sleep(500);
                throw;
            }

            throw new InvalidOperationException("unreachable");
        }
    }
}
