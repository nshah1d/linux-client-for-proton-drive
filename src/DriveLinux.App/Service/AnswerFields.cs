using System.Text.Json;
using System.Text.Json.Nodes;

namespace DriveLinux.App.Service;

/// <summary>
/// A field of a service answer that holds another kind of value than the app reads there, or is missing where the app
/// needs it. The message names the field by its path from the answer's operation, as <c>$.status[0].root_id</c>, and says
/// what it held, so the diagnostic shows where the app and the service disagree.
/// </summary>
public sealed class UnreadableAnswerException(string message) : Exception(message);

/// <summary>
/// Reads the fields of the service's answers. A field that is absent or null reads as null; one that holds another kind of
/// value throws <see cref="UnreadableAnswerException"/> naming it, as does reading a field of something that is not an object.
/// </summary>
public static class AnswerFields
{
    /// <summary>The text at a field, or null when the field is absent or null.</summary>
    /// <exception cref="UnreadableAnswerException">The field holds something other than text.</exception>
    public static string? Text(this JsonNode? parent, string name) => Read<string>(parent, name, "text");

    /// <summary>The whole number at a field, or null when the field is absent or null.</summary>
    /// <exception cref="UnreadableAnswerException">The field holds something other than a whole number in range.</exception>
    public static long? Whole(this JsonNode? parent, string name) => ReadValue<long>(parent, name, "a whole number");

    /// <summary>The identity at a field, a whole number within the range identities take, or null when absent or null.</summary>
    /// <exception cref="UnreadableAnswerException">The field holds something other than a whole number in that range.</exception>
    public static int? Identity(this JsonNode? parent, string name) => ReadValue<int>(parent, name, "a whole number");

    /// <summary>The number at a field, or null when the field is absent or null.</summary>
    /// <exception cref="UnreadableAnswerException">The field holds something other than a number.</exception>
    public static double? Real(this JsonNode? parent, string name) => ReadValue<double>(parent, name, "a number");

    /// <summary>The true or false at a field, or null when the field is absent or null.</summary>
    /// <exception cref="UnreadableAnswerException">The field holds something other than true or false.</exception>
    public static bool? Flag(this JsonNode? parent, string name) => ReadValue<bool>(parent, name, "true or false");

    /// <summary>The text an array element holds, or null when it is null.</summary>
    /// <exception cref="UnreadableAnswerException">The element holds something other than text.</exception>
    public static string? AsText(this JsonNode? element) => element is null ? null : Convert<string>(element, "text");

    /// <summary>The refusal of a field the app needs that the answer does not carry.</summary>
    public static UnreadableAnswerException Missing(JsonNode? parent, string name) =>
        new($"Sync status is missing {PathOf(parent)}.{name}");

    private static T? Read<T>(JsonNode? parent, string name, string expected)
        where T : class =>
        Field(parent, name) is { } node ? Convert<T>(node, expected) : null;

    private static T? ReadValue<T>(JsonNode? parent, string name, string expected)
        where T : struct =>
        Field(parent, name) is { } node ? Convert<T>(node, expected) : null;

    private static JsonNode? Field(JsonNode? parent, string name) => parent switch
    {
        null => null,
        JsonObject holder => holder[name],
        _ => throw new UnreadableAnswerException($"Couldn't read sync status: {parent.GetPath()} contains {KindOf(parent)}; expected an object"),
    };

    private static T Convert<T>(JsonNode node, string expected) =>
        node is JsonValue value && value.TryGetValue<T>(out var read)
            ? read
            : throw new UnreadableAnswerException($"Couldn't read sync status: {node.GetPath()} contains {KindOf(node)}; expected {expected}");

    private static string PathOf(JsonNode? node) => node?.GetPath() ?? "$";

    private static string KindOf(JsonNode node) => node.GetValueKind() switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "text",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "true or false",
        _ => "null",
    };
}

/// <summary>
/// Hands each answer's result back under its operation's name, so a field read from it names the answer it came from:
/// <c>$.status[0].root_id</c> rather than <c>$[0].root_id</c>.
/// </summary>
public sealed class NamedAnswers(IServiceClient service) : IServiceClient
{
    public bool SessionStored => service.SessionStored;

    public async Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var answer = await service.SendAsync(operation, arguments, idempotencyKey, cancellationToken).ConfigureAwait(false);
        if (answer?.Result is not { } result)
        {
            return answer;
        }

        var holder = new JsonObject { [operation] = result.Parent is null ? result : result.DeepClone() };
        return answer with { Result = holder[operation] };
    }
}
