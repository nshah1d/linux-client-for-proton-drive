using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DriveLinux.Service.Control;

/// <summary>Answers control requests; one handler serves the app and scripts alike.</summary>
public interface IControlHandler
{
    Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The limits one control connection is served under. Every bound applies to every connection, so no caller, however
/// it behaves, holds more of the service than these allow.
/// </summary>
/// <param name="MaxConnections">The most connections served at once; a connection beyond them is refused and closed.</param>
/// <param name="IdleDeadline">How long a connection may wait between requests before it is closed.</param>
/// <param name="LineDeadline">How long a request line may take to arrive once its first byte has.</param>
/// <param name="WriteDeadline">How long a response may take to be written before the connection is closed.</param>
public sealed record ControlLimits(int MaxConnections, TimeSpan IdleDeadline, TimeSpan LineDeadline, TimeSpan WriteDeadline)
{
    /// <summary>The service's limits: sixteen connections, two idle minutes, and ten seconds for a line or a response.</summary>
    public static ControlLimits Default { get; } = new(16, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
}

/// <summary>
/// The service's only control interface: a Unix domain socket in a directory only its user can enter, accepting a
/// connection only when the kernel reports the peer as that same user, and exchanging one JSON request and one JSON
/// response per line.
/// </summary>
/// <remarks>
/// <para>
/// The directory is mode 0700 and the socket 0600, so the kernel refuses other users before they connect; the peer
/// check refuses anything that reaches the socket by another route, such as an inherited descriptor. The user is the
/// boundary the machine enforces, and every caller running as that user is trusted to the same degree: the tiers of
/// operations, not the socket, are what keep destructive acts deliberate.
/// </para>
/// <para>
/// A caller running as the user can still be broken or hostile, so what any connection can cost the service is
/// bounded. A request line is read as bytes and refused as soon as it passes <see cref="MaxLineBytes"/>, so an
/// unterminated line never grows past the limit; it is decoded as strict UTF-8, so bytes that are not text are refused
/// rather than replaced. At most <see cref="ControlLimits.MaxConnections"/> connections are served at once; a
/// connection that waits too long between requests, takes too long to send a line, or does not read its responses is
/// closed. Every connection is tracked, and disposal waits for each to end.
/// </para>
/// <para>
/// A malformed line, text that is not UTF-8 or an unsupported protocol version is refused with a typed error and the
/// connection stays open; a line over the limit is refused and the connection closed, because the rest of the line
/// cannot be told apart from the next request. Every response passes through the redactor before it is written, so a
/// secret cannot leave by any route the handler did not foresee.
/// </para>
/// </remarks>
public sealed class ControlServer : IAsyncDisposable
{
    /// <summary>The longest request line read, in bytes and without its newline; anything longer is refused and the connection closed.</summary>
    public const int MaxLineBytes = 1024 * 1024;

    private const int SolSocket = 1;
    private const int SoPeerCred = 17;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _socketPath;
    private readonly IControlHandler _handler;
    private readonly Redactor _redactor;
    private readonly uint _ownerUid;
    private readonly ControlLimits _limits;
    private readonly CancellationTokenSource _stopping = new();
    private readonly HashSet<Task> _connections = [];
    private int _served;
    private Socket? _listener;
    private Task? _accepting;

    /// <param name="socketPath">The path the socket listens at.</param>
    /// <param name="handler">What answers each request.</param>
    /// <param name="redactor">What takes the registered secrets out of every response before it is written.</param>
    /// <param name="ownerUid">The only user whose connections are served.</param>
    /// <param name="limits">The limits each connection is served under; <see cref="ControlLimits.Default"/> when null.</param>
    public ControlServer(string socketPath, IControlHandler handler, Redactor redactor, uint ownerUid, ControlLimits? limits = null)
    {
        _socketPath = socketPath;
        _handler = handler;
        _redactor = redactor;
        _ownerUid = ownerUid;
        _limits = limits ?? ControlLimits.Default;
    }

    /// <summary>The first pause after a failed accept; each failure in a row doubles it, up to <see cref="AcceptRetryLongest"/>.</summary>
    private static readonly TimeSpan AcceptRetryFirst = TimeSpan.FromMilliseconds(50);

    /// <summary>The longest pause between failed accepts, so a full descriptor table is not spun on and service returns within a second of it easing.</summary>
    private static readonly TimeSpan AcceptRetryLongest = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Raised with the first failure to accept in each run of failures not caused by a stop, so the host reports a lasting
    /// shortage once rather than once a second.
    /// </summary>
    internal event Action<Exception>? AcceptFailed;

    /// <summary>Asked before each accept; a test returns an exception from it to fail that accept as a full descriptor table does.</summary>
    internal Func<Exception?>? BeforeAccept { get; set; }

    /// <summary>The connections open now, served or being refused.</summary>
    internal int OpenConnections
    {
        get
        {
            lock (_connections)
            {
                return _connections.Count;
            }
        }
    }

    public void Start()
    {
        var directory = Path.GetDirectoryName(_socketPath)!;
        Directory.CreateDirectory(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // A socket file left by an instance that ended without cleaning up; the state directory's lock proves no
        // instance is running, so nothing can be listening on it.
        if (File.Exists(_socketPath))
        {
            File.Delete(_socketPath);
        }

        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _listener.Listen(16);
        _accepting = AcceptAsync(_stopping.Token);
    }

    /// <summary>
    /// Stops accepting, cancels every connection's reads, writes and request, and waits for each connection to end, so
    /// nothing the server started outlives it.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        _listener?.Dispose();
        if (_accepting is not null)
        {
            try
            {
                await _accepting.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // Stopping is the expected end of the accept loop, whichever of these the closed listener raised.
            }
        }

        Task[] open;
        lock (_connections)
        {
            open = [.. _connections];
        }

        // Each connection ends on the cancellation and never throws, so waiting for all of them ends.
        await Task.WhenAll(open).ConfigureAwait(false);
        if (File.Exists(_socketPath))
        {
            File.Delete(_socketPath);
        }

        _stopping.Dispose();
    }

    /// <summary>The user the kernel reports for the process at the other end of a connection.</summary>
    internal static uint PeerUid(Socket socket)
    {
        Span<byte> credentials = stackalloc byte[12];
        socket.GetRawSocketOption(SolSocket, SoPeerCred, credentials);
        return BitConverter.ToUInt32(credentials[4..8]);
    }

    /// <summary>
    /// Accepts connections until the server stops. Only a stop ends the loop: any other failure to accept, such as a full
    /// descriptor table, waits a moment that doubles on each failure in a row up to a second, and accepts again, so the
    /// socket the app and scripts use is never left open with nothing answering it.
    /// </summary>
    private async Task AcceptAsync(CancellationToken stopping)
    {
        var pause = AcceptRetryFirst;
        while (!stopping.IsCancellationRequested)
        {
            Socket connection;
            try
            {
                connection = await AcceptOnceAsync(stopping).ConfigureAwait(false);
                pause = AcceptRetryFirst;
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is SocketException or IOException or InvalidOperationException)
            {
                if (pause == AcceptRetryFirst)
                {
                    AcceptFailed?.Invoke(exception);
                }
                try
                {
                    await Task.Delay(pause, stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, AcceptRetryLongest.Ticks));
                continue;
            }

            var admitted = Interlocked.Increment(ref _served) <= _limits.MaxConnections;
            if (!admitted)
            {
                Interlocked.Decrement(ref _served);
            }

            // Each connection runs off the accept loop, and is tracked before its end can remove it.
            var serving = Task.Run(() => admitted ? ServeAsync(connection, stopping) : RefuseAsync(connection, stopping), CancellationToken.None);
            lock (_connections)
            {
                _connections.Add(serving);
            }

            _ = serving.ContinueWith(
                ended =>
                {
                    lock (_connections)
                    {
                        _connections.Remove(ended);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private ValueTask<Socket> AcceptOnceAsync(CancellationToken stopping) =>
        BeforeAccept?.Invoke() is { } failure ? ValueTask.FromException<Socket>(failure) : _listener!.AcceptAsync(stopping);

    private async Task RefuseAsync(Socket connection, CancellationToken stopping)
    {
        try
        {
            using (connection)
            await using (var stream = new NetworkStream(connection, ownsSocket: false))
            {
                await TryWriteAsync(stream, Protocol.Refused(string.Empty, "too_many_connections", $"The service is busy with {_limits.MaxConnections} connections. Try again"), stopping).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The caller went away or the service is stopping; a refusal it never read changes nothing.
        }
    }

    private async Task ServeAsync(Socket connection, CancellationToken stopping)
    {
        try
        {
            using (connection)
            await using (var stream = new NetworkStream(connection, ownsSocket: false))
            {
                if (PeerUid(connection) != _ownerUid)
                {
                    await TryWriteAsync(stream, Protocol.Refused(string.Empty, "peer_not_owner", "The connection does not come from the service's own user"), stopping).ConfigureAwait(false);
                    return;
                }

                var lines = new RequestLineReader(stream, MaxLineBytes);
                while (true)
                {
                    var read = await lines.ReadAsync(_limits.IdleDeadline, _limits.LineDeadline, stopping).ConfigureAwait(false);
                    if (read.Outcome == LineOutcome.TooLong)
                    {
                        await TryWriteAsync(stream, Protocol.Refused(string.Empty, "request_too_long", $"A request line may hold at most {MaxLineBytes} bytes"), stopping).ConfigureAwait(false);
                        return;
                    }

                    if (read.Outcome != LineOutcome.Line)
                    {
                        return;
                    }

                    var response = Decode(read.Bytes) is { } line
                        ? await DispatchAsync(line, stopping).ConfigureAwait(false)
                        : Protocol.Refused(string.Empty, "invalid_encoding", "A request line must be UTF-8 text");
                    if (!await TryWriteAsync(stream, response, stopping).ConfigureAwait(false))
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The caller went away or the service is stopping; an unanswered request is the caller's unknown outcome.
        }
        finally
        {
            Interlocked.Decrement(ref _served);
        }
    }

    private static string? Decode(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes.Span);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private async Task<ControlResponse> DispatchAsync(string line, CancellationToken stopping)
    {
        ControlRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<ControlRequest>(line, Protocol.Json);
        }
        catch (JsonException exception)
        {
            return Protocol.Refused(string.Empty, "malformed_request", exception.Message);
        }

        if (request is null || string.IsNullOrEmpty(request.Operation))
        {
            return Protocol.Refused(request?.RequestId ?? string.Empty, "malformed_request", "A request needs an operation");
        }

        if (request.Version != Protocol.Version)
        {
            return Protocol.Refused(request.RequestId, "unsupported_version", $"This service speaks protocol version {Protocol.Version}");
        }

        try
        {
            return await _handler.HandleAsync(request, stopping).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ControlResponse(Protocol.Version, request.RequestId, ResultClass.Failed, Error: new ControlError("internal_error", exception.Message));
        }
    }

    /// <summary>
    /// Writes a response after redaction, within the write deadline, and returns whether it was written. A response that
    /// cannot be redacted or encoded is replaced by a failure saying so, never written as it was and never dropped
    /// without an answer. A caller that does not read its responses is closed at the deadline.
    /// </summary>
    private async Task<bool> TryWriteAsync(Stream stream, ControlResponse response, CancellationToken stopping)
    {
        string line;
        try
        {
            line = JsonSerializer.Serialize(_redactor.Redact(response), Protocol.Json);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or JsonException)
        {
            line = JsonSerializer.Serialize(
                new ControlResponse(Protocol.Version, response.RequestId, ResultClass.Failed, Error: new ControlError("unencodable_response", "Couldn't prepare the sync service's reply")),
                Protocol.Json);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(_limits.WriteDeadline);
        try
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>How a request line read ended.</summary>
internal enum LineOutcome
{
    /// <summary>A whole line arrived.</summary>
    Line,

    /// <summary>The line passed the byte limit before its newline.</summary>
    TooLong,

    /// <summary>The caller closed its end, discarding any part of a line.</summary>
    Ended,

    /// <summary>No line began within the idle deadline, or a line begun did not end within the line deadline.</summary>
    TimedOut,
}

/// <summary>
/// Reads newline-ended lines from a stream as bytes into a buffer that never grows past the limit and one byte, keeping
/// bytes after a newline for the next line.
/// </summary>
internal sealed class RequestLineReader(Stream stream, int maxBytes)
{
    private const int FirstCapacity = 4096;
    private byte[] _buffer = new byte[FirstCapacity];
    private int _start;
    private int _end;

    public async Task<(LineOutcome Outcome, ReadOnlyMemory<byte> Bytes)> ReadAsync(TimeSpan idleDeadline, TimeSpan lineDeadline, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lineBegun = _end > _start;
        deadline.CancelAfter(lineBegun ? lineDeadline : idleDeadline);
        var searched = _start;
        while (true)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', searched, _end - searched);
            if (newline >= 0)
            {
                if (newline - _start > maxBytes)
                {
                    return (LineOutcome.TooLong, default);
                }

                var line = _buffer.AsMemory(_start, newline - _start).ToArray();
                _start = newline + 1;
                return (LineOutcome.Line, line);
            }

            if (_end - _start > maxBytes)
            {
                return (LineOutcome.TooLong, default);
            }

            searched = _end;
            if (_end == _buffer.Length)
            {
                MakeRoom();
                searched = _end;
            }

            int read;
            try
            {
                read = await stream.ReadAsync(_buffer.AsMemory(_end), deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (LineOutcome.TimedOut, default);
            }

            if (read == 0)
            {
                return (LineOutcome.Ended, default);
            }

            _end += read;
            if (!lineBegun)
            {
                // The first bytes of a line start its own deadline.
                lineBegun = true;
                deadline.CancelAfter(lineDeadline);
            }
        }
    }

    /// <summary>
    /// Moves the unread bytes to the start of the buffer, and grows it, never past the limit and one byte, when they
    /// fill it.
    /// </summary>
    private void MakeRoom()
    {
        var unread = _end - _start;
        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, unread);
            _start = 0;
            _end = unread;
        }

        if (_end == _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Min(_buffer.Length * 2, maxBytes + 1));
        }
    }
}
