using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DriveLinux.Service.Control;

/// <summary>
/// Sends one request to the service and returns its answer, telling apart a request that could not be sent from one
/// whose outcome is unknown.
/// </summary>
/// <remarks>
/// A service that cannot be reached received nothing, so the answer is unavailable. Once the request has been written,
/// a lost connection, a timeout or an unreadable answer leaves the outcome unknown, and the caller must query the
/// operation rather than assume either result. An answer for a different request identity is unknown for the same
/// reason. The service refuses some connections before reading a request, and closes them once it has written why;
/// a request written after that close fails, yet the refusal is already waiting to be read and is the service's
/// definite answer, so a failed write is followed by one read for it, and only its absence leaves the outcome unknown.
/// </remarks>
public static class CommandClient
{
    public static async Task<ControlResponse> SendAsync(string socketPath, ControlRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException exception)
        {
            return new ControlResponse(Protocol.Version, request.RequestId, ResultClass.Unavailable, Error: new ControlError("service_unavailable", exception.Message));
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
        await using (writer.ConfigureAwait(false))
        {
            try
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(request, Protocol.Json).AsMemory(), deadline.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException)
            {
                var refusal = await ReadAnswerAsync(stream, request, deadline.Token).ConfigureAwait(false);
                return refusal is { Class: ResultClass.Refused, RequestId.Length: 0 }
                    ? refusal
                    : Unknown(request, $"The request may not have reached the service: {exception.Message}");
            }

            return await ReadAnswerAsync(stream, request, deadline.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the service's answer line, or an unknown outcome when none can be read or it answers another request.</summary>
    private static async Task<ControlResponse> ReadAnswerAsync(Stream stream, ControlRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                return Unknown(request, "The service closed the connection before replying. The outcome is unknown");
            }

            var response = JsonSerializer.Deserialize<ControlResponse>(line, Protocol.Json);
            if (response is null || (response.RequestId != request.RequestId && response.RequestId.Length > 0))
            {
                return Unknown(request, "The service's reply belongs to a different request");
            }

            return response;
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or JsonException)
        {
            return Unknown(request, $"Couldn't read a reply. The outcome is unknown: {exception.Message}");
        }
    }

    private static ControlResponse Unknown(ControlRequest request, string message) =>
        new(Protocol.Version, request.RequestId, ResultClass.Unknown, Error: new ControlError("outcome_unknown", message));
}
