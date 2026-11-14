using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DriveLinux.App.Service;

/// <summary>One answer from the service: its class, its result, and the error code and message of a refusal.</summary>
public sealed record ServiceAnswer(string Class, JsonNode? Result, string? ErrorCode, string? ErrorMessage)
{
    public bool Completed => Class == "completed";
}

/// <summary>The app's only route to the service: one request per call over the service's control socket.</summary>
public interface IServiceClient
{
    /// <summary>Sends one request and returns its answer, or null when the service does not answer.</summary>
    Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the service has a session stored. Its unit starts only once one is, so a service that does not answer and
    /// has none is waiting for the first sign-in rather than failing.
    /// </summary>
    bool SessionStored => true;
}

/// <summary>
/// Speaks the service's line protocol: one JSON request per line, one JSON answer per line, over the owner-only socket
/// the unit's runtime directory holds. The app never reaches the service any other way.
/// </summary>
public sealed class ServiceClient(string socketPath) : IServiceClient
{
    /// <summary>The socket of the installed service, in the unit's runtime directory.</summary>
    public const string InstalledSocket = "/run/drive-linux/control.sock";

    /// <summary>
    /// The installed launcher: its sign-in is what the app opens in a terminal for the person to complete, and its `app`
    /// command is how the desktop starts the app, from the menu entry and the autostart entry alike.
    /// </summary>
    public const string InstalledLauncher = "/opt/drive-linux/drive-linux";

    /// <summary>The installed service's stored session, in the unit's state directory, whose presence the unit's start condition reads.</summary>
    public const string InstalledSessionStore = "/var/lib/drive-linux/session.store";

    public bool SessionStored => File.Exists(InstalledSessionStore);

    private const int ProtocolVersion = 1;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    public async Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), deadline.Token).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            var request = new JsonObject
            {
                ["v"] = ProtocolVersion,
                ["id"] = Guid.NewGuid().ToString("N"),
                ["op"] = operation,
                ["key"] = idempotencyKey,
                ["args"] = arguments,
                ["caller"] = "app",
            };
            await stream.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"), deadline.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var line = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            return line is null ? null : Parse(line);
        }
        catch (Exception exception) when (exception is SocketException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Reads one answer line; a line that is not an answer reads as no answer.</summary>
    internal static ServiceAnswer? Parse(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is not JsonObject answer || answer["class"]?.GetValue<string>() is not { } answerClass)
            {
                return null;
            }

            var error = answer["error"] as JsonObject;
            return new ServiceAnswer(answerClass, answer["result"]?.DeepClone(), error?["code"]?.GetValue<string>(), error?["message"]?.GetValue<string>());
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
