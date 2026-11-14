using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DriveLinux.Service.Control;

/// <summary>
/// Removes secrets from everything the service returns or logs: every value it was told is secret, armoured OpenPGP
/// blocks, bearer and basic credentials, and the value of any property whose name marks it as secret.
/// </summary>
/// <remarks>
/// Redaction runs on the finished response, so a secret that reaches a message by any route, an exception text included,
/// is caught at the one place every response passes. A secret is registered by the component that holds it, before it
/// can appear anywhere.
/// </remarks>
public sealed partial class Redactor
{
    public const string Mask = "[redacted]";

    private static readonly string[] SecretNames = ["token", "password", "passphrase", "secret", "private_key", "session_key", "access_token", "refresh_token", "key_material"];

    private readonly ConcurrentDictionary<string, byte> _secrets = new(StringComparer.Ordinal);

    /// <summary>Registers a value that must never appear in a response or a log. Values shorter than eight characters are refused.</summary>
    public void Register(string secret)
    {
        if (secret.Length < 8)
        {
            throw new ArgumentException("A secret shorter than eight characters would mask ordinary text.", nameof(secret));
        }

        _secrets[secret] = 0;
    }

    public string Redact(string text)
    {
        foreach (var secret in _secrets.Keys)
        {
            text = text.Replace(secret, Mask, StringComparison.Ordinal);
        }

        text = ArmouredBlock().Replace(text, Mask);
        return AuthorisationValue().Replace(text, match => IsCredential(text, match) ? $"{match.Groups[1].Value} {Mask}" : match.Value);
    }

    /// <summary>
    /// A redacted copy of a JSON tree: every string redacted, and the value of any property whose name marks it secret
    /// replaced. The tree passed in is left as it was.
    /// </summary>
    public JsonNode? Redact(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (name, value) in obj)
                {
                    copy[name] = IsSecretName(name) && value is not null ? JsonValue.Create(Mask) : Redact(value);
                }

                return copy;

            case JsonArray array:
                var items = new JsonArray();
                foreach (var item in array)
                {
                    items.Add(Redact(item));
                }

                return items;

            case JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.String:
                return JsonValue.Create(Redact(value.GetValue<string>()));

            default:
                return node?.DeepClone();
        }
    }

    /// <summary>Whether text still holds a registered secret, an armoured block or a bearer or basic credential.</summary>
    public bool Holds(string text) =>
        _secrets.Keys.Any(secret => text.Contains(secret, StringComparison.Ordinal))
        || ArmouredBlock().IsMatch(text)
        || AuthorisationValue().Matches(text).Any(match => IsCredential(text, match));

    public ControlResponse Redact(ControlResponse response) => response with
    {
        Result = Redact(response.Result),
        Error = response.Error is { } error ? error with { Message = Redact(error.Message) } : null,
    };

    private static bool IsSecretName(string name) =>
        SecretNames.Any(secret => name.Replace("-", "_", StringComparison.Ordinal).Contains(secret, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"-----BEGIN PGP [A-Z ]+-----[\s\S]*?(-----END PGP [A-Z ]+-----|$)")]
    private static partial Regex ArmouredBlock();

    /// <summary>
    /// Whether the token after a Bearer or Basic scheme word is a credential rather than ordinary text: any token in an
    /// Authorization header, and elsewhere a token shaped as a JSON Web Token's three parts or a run of at least sixteen
    /// characters holding a letter and a digit, as generated credentials are. "Basic installation", or a folder named
    /// "Basic Recipes" in an item's path, is left as it is; a credential the service holds is registered and masked by
    /// its value whatever surrounds it.
    /// </summary>
    private static bool IsCredential(string text, Match match)
    {
        var before = text.AsSpan(0, match.Index).TrimEnd();
        if (before.EndsWith("authorization:", StringComparison.OrdinalIgnoreCase) || before.EndsWith("authorization=", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var token = match.Groups[2].Value.TrimEnd('=');
        return (token.Split('.') is { Length: 3 } parts && parts.All(part => part.Length > 0))
            || (token.Length >= 16 && token.Any(char.IsAsciiDigit) && token.Any(char.IsAsciiLetter));
    }

    /// <summary>A Bearer or Basic scheme word that does not continue a path or a name, and the token after it.</summary>
    [GeneratedRegex(@"(?<![\w/.-])(Bearer|Basic)[ \t]+([A-Za-z0-9._~+/=-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex AuthorisationValue();
}
