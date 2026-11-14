using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DriveLinux.Service.Control;

/// <summary>What a response says about the request, each class with its own command exit code.</summary>
public enum ResultClass
{
    /// <summary>An inspection that read current state and changed nothing.</summary>
    Completed,

    /// <summary>Work admitted under an operation identifier; acceptance is not completion.</summary>
    Accepted,

    /// <summary>Refused before admission: nothing was started or changed.</summary>
    Refused,

    /// <summary>Admitted or attempted and failed; the result says what, if anything, took effect.</summary>
    Failed,

    /// <summary>The request was sent and its outcome cannot be known, as when the connection is lost before the answer.</summary>
    Unknown,

    /// <summary>No service could be reached, so nothing was sent.</summary>
    Unavailable,
}

/// <summary>A typed error: a stable code a caller can branch on, and a message for a person.</summary>
public sealed record ControlError(string Code, string Message);

/// <summary>One request line: protocol version, request identity, operation, idempotency key, arguments and caller label.</summary>
/// <param name="Version">The protocol version the request is written in; any but the service's own is refused.</param>
/// <param name="RequestId">The request's identity, which its response carries.</param>
/// <param name="Operation">The operation asked for.</param>
/// <param name="IdempotencyKey">The key an admitted operation is admitted under once, or null for an operation that takes none.</param>
/// <param name="Arguments">The operation's arguments, or null for none.</param>
/// <param name="Caller">A label for attribution in the journal; it authenticates nothing.</param>
public sealed record ControlRequest(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("id")] string RequestId,
    [property: JsonPropertyName("op")] string Operation,
    [property: JsonPropertyName("key")] string? IdempotencyKey = null,
    [property: JsonPropertyName("args")] JsonObject? Arguments = null,
    [property: JsonPropertyName("caller")] string? Caller = null);

/// <summary>One response line, answering the request with the same identity.</summary>
public sealed record ControlResponse(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("id")] string RequestId,
    [property: JsonPropertyName("class")] ResultClass Class,
    [property: JsonPropertyName("result")] JsonNode? Result = null,
    [property: JsonPropertyName("error")] ControlError? Error = null);

/// <summary>The protocol's fixed facts: its version, its encoding and the exit code of each result class.</summary>
public static class Protocol
{
    public const int Version = 1;

    /// <summary>The exit code a command returns when its own arguments are wrong, before anything is sent.</summary>
    public const int UsageExitCode = 2;

    public static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    /// <summary>
    /// The exit status of a command refused because its state directory cannot be used, which stays so until it is
    /// repaired; the unit does not restart on it. It is EX_CONFIG, "Something was found in an unconfigured or
    /// misconfigured state", in sysexits.h(3head): https://man7.org/linux/man-pages/man3/sysexits.h.3head.html
    /// </summary>
    public const int StateDirectoryUnusable = 78;

    /// <summary>The exit code for each result class, one to one, so a script can branch on the code alone.</summary>
    public static int ExitCode(ResultClass resultClass) => resultClass switch
    {
        ResultClass.Completed => 0,
        ResultClass.Accepted => 10,
        ResultClass.Refused => 20,
        ResultClass.Failed => 30,
        ResultClass.Unknown => 40,
        ResultClass.Unavailable => 50,
        _ => throw new ArgumentOutOfRangeException(nameof(resultClass)),
    };

    /// <summary>
    /// How long a command waits for the answer to an operation. Listing a root's Trash and planning a purge each read every
    /// trashed object of the volume from Proton, so their answer takes as long as Proton does, and ten minutes still ends
    /// the wait on a service that never answers; every other operation is waited on for 30 seconds.
    /// </summary>
    public static TimeSpan AnswerWait(string operation) =>
        operation is "trash" or "plan_purge" ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether a failure means the state cannot be used until someone repairs it, so the exit status is the one the unit does
    /// not restart on. A store that merely could not be read may read at the next start, and stays a failure systemd retries.
    /// </summary>
    public static bool MeansStateUnusable(Exception exception) =>
        exception is DriveLinux.Sync.StoreFromNewerBuildException or DriveLinux.Sync.StateDamagedException { Condition: DriveLinux.Sync.StoreCondition.Damaged };

    public static ControlResponse Refused(string requestId, string code, string message) =>
        new(Version, requestId, ResultClass.Refused, Error: new ControlError(code, message));
}
