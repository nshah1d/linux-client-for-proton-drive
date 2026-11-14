using System.Text.Json;

namespace DriveLinux.Service.Remote;

/// <summary>The signed-in account as the app shows it: its address, its display name, and its storage used and available.</summary>
public sealed record AccountSummary(string Address, string? DisplayName, long UsedBytes, long MaxBytes)
{
    // Proton's field names in its user answer, which are its wire format and not this record's properties.
    private const string DisplayNameField = "DisplayName";

    /// <summary>
    /// Reads Proton's answer to its user request: the response's `User` object, whose `Email`, `DisplayName`,
    /// `UsedSpace` and `MaxSpace` the account module's own user record declares.
    /// </summary>
    /// <exception cref="InvalidDataException">The answer is not a successful user response with those fields.</exception>
    public static AccountSummary FromUserResponse(JsonElement response)
    {
        if (!response.TryGetProperty("Code", out var code) || code.ValueKind != JsonValueKind.Number || code.GetInt32() != 1000)
        {
            throw new InvalidDataException("Proton Drive didn't return the account details successfully");
        }

        if (!response.TryGetProperty("User", out var user)
            || !user.TryGetProperty("Email", out var email) || email.ValueKind != JsonValueKind.String
            || !user.TryGetProperty("UsedSpace", out var used) || !used.TryGetInt64(out var usedBytes)
            || !user.TryGetProperty("MaxSpace", out var max) || !max.TryGetInt64(out var maxBytes))
        {
            throw new InvalidDataException("Proton Drive's reply is missing the account's email address and storage details");
        }

        var displayName = user.TryGetProperty(DisplayNameField, out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
        return new AccountSummary(email.GetString()!, displayName, usedBytes, maxBytes);
    }
}

/// <summary>Reads the signed-in account's summary from Proton.</summary>
internal interface IAccountReader
{
    Task<AccountSummary> AccountAsync(CancellationToken cancellationToken);
}

/// <summary>Ends the signed-in account's session on Proton, as signing out does.</summary>
internal interface ISessionEnder
{
    /// <summary>Ends the session; throws when Proton does not confirm it, which leaves the session running.</summary>
    Task EndSessionAsync();
}
