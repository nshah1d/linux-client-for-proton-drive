using System.Security.Cryptography;
using DriveLinux.Service.Control;
using Proton.Sdk.Caching;

namespace DriveLinux.Service.Sessions;

/// <summary>
/// How the client presents itself to Proton and to the person signing in, under the SDK's usage guidelines for
/// personal projects: https://github.com/ProtonDriveApps/sdk/blob/99a87d6637885d27b03a9bb11d2ecede29653bda/README.md#usage-guidelines-for-personal-projects
/// </summary>
public static class ClientIdentity
{
    /// <summary>
    /// The <c>x-pm-appversion</c> value, in the guidelines' pattern for third-party clients,
    /// <c>external-drive-{name}@{semver}-{channel}</c>, so it never passes for a first-party client.
    /// </summary>
    public const string AppVersion = "external-drive-drive_linux@1.5.0";

    /// <summary>
    /// The client identifier a browser sign-in names to Proton's account page: the one Proton's own command line gives
    /// third-party builds, so the page knows the session it hands over goes to an unofficial client.
    /// </summary>
    public const string AuthClientId = "external-drive";

    /// <summary>The guidelines' credential handling disclosure, shown before the person is sent to sign in.</summary>
    public const string Disclaimer = "This is a third-party application not officially supported by Proton.";
}

/// <summary>What a completed sign-in grants, read from the session once every step has succeeded.</summary>
public sealed record SessionGrant(string SessionId, string UserId, string Username, string AccessToken, string RefreshToken, IReadOnlyList<string> Scopes);

/// <summary>An authenticated session with Proton's account service, handed over by a browser sign-in or resumed from the store.</summary>
public interface IAccountSession
{
    /// <summary>Raised with the new access and refresh tokens whenever the session refreshes them.</summary>
    event Action<string, string>? TokensRefreshed;

    /// <summary>Raised when the session ends: its refresh token is no longer accepted, or it was ended on request.</summary>
    event Action? Ended;

    /// <summary>Makes an authenticated request, refreshing the tokens if the service asks for it.</summary>
    Task RefreshScopesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Exchanges the refresh token for new tokens, as the session does when Proton refuses its access token, raising
    /// <see cref="TokensRefreshed"/> with what it then holds. Proton refusing the refresh token ends the session; any other
    /// failure leaves it holding the tokens it had.
    /// </summary>
    Task RefreshTokensAsync(CancellationToken cancellationToken);

    /// <summary>Unlocks the default address's private keys with the stored passphrases; returns how many opened.</summary>
    Task<int> UnlockKeysAsync(CancellationToken cancellationToken);

    Task<SessionGrant> GrantAsync(CancellationToken cancellationToken);

    /// <summary>Ends the session on the server.</summary>
    Task EndAsync();
}

/// <summary>A sign-in waiting for the person to complete it in a browser.</summary>
public interface IBrowserSignIn
{
    /// <summary>
    /// The account page to open. Its fragment carries the one-time key that seals the account's key password on its way
    /// back, so the address is a secret for as long as the sign-in is open.
    /// </summary>
    string Address { get; }

    /// <summary>
    /// Waits for the browser to complete the sign-in, then returns the session it hands over with the account's key
    /// password given to every user key in <paramref name="secretCache"/>.
    /// </summary>
    Task<IAccountSession> CompleteAsync(ICacheRepository secretCache, CancellationToken cancellationToken);
}

/// <summary>Proton's account service: a sign-in completed in a browser, or a session resumed from the store.</summary>
public interface IAccountService
{
    Task<IBrowserSignIn> BeginBrowserSignInAsync(CancellationToken cancellationToken);

    /// <param name="content">The stored session to resume.</param>
    /// <param name="secretCache">Where the stored account key passphrases are read from.</param>
    IAccountSession ResumeSession(SessionContent content, ICacheRepository secretCache);
}

/// <summary>Where the commands write what the person signing in or checking a session needs to see.</summary>
public interface ITerminal
{
    void WriteLine(string text);

    /// <summary>Writes a line the person at the terminal must see as it is, such as a one-time sign-in address.</summary>
    void WriteToPerson(string text) => WriteLine(text);

    /// <summary>
    /// Gets whether what <see cref="WriteToPerson"/> writes reaches a person and nothing else, as a terminal does, rather
    /// than a pipe, a file or a log that keeps it.
    /// </summary>
    bool ReachesOnlyAPerson => true;
}

/// <summary>
/// Holds the account module's secret cache entries in memory while a sign-in is under way, so that nothing reaches the
/// store until the whole session has succeeded and is written in one replacement.
/// </summary>
internal sealed class StagingCacheRepository : ICacheRepository
{
    private readonly Dictionary<string, byte[]> _entries = new(StringComparer.Ordinal);

    public string? Format { get; private set; }

    public IReadOnlyDictionary<string, byte[]> Entries => _entries;

    public ValueTask EnsureValueFormatVersionAsync(string valueFormatVersion, CancellationToken cancellationToken)
    {
        if (Format != valueFormatVersion)
        {
            _entries.Clear();
            Format = valueFormatVersion;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken)
    {
        _entries[key] = value.ToArray();
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken)
    {
        _entries.Remove(key);
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync()
    {
        _entries.Clear();
        return ValueTask.CompletedTask;
    }

    public ValueTask<byte[]?> TryGetAsync(string key, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_entries.TryGetValue(key, out var value) && value.Length > 0 ? value : null);

    public ValueTask DisposeAsync()
    {
        foreach (var value in _entries.Values)
        {
            CryptographicOperations.ZeroMemory(value);
        }

        _entries.Clear();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Signs one account in through the browser and stores the session. It states that the client is a third-party
/// application before sending the person anywhere, and never asks for or handles a password: Proton's own sign-in page
/// answers any human-verification challenge, second factor and mailbox password, and hands back a session with the
/// account's key password. The session is stored only after the account's keys are proved to unlock with that key
/// password. A sign-in that cannot finish asks the server to end the session it was given and stores nothing.
/// </summary>
/// <remarks>
/// A stored session is replaced only when Proton has ended it, as it does when the session is revoked, and only by a
/// session of the same user, so a sign-in can never put one account's session over another's roots, journal and
/// caches. A stored session that still works, or that cannot be proved either way, is never replaced.
/// </remarks>
public static class SignInFlow
{
    /// <returns>A command exit code: completed, refused or failed.</returns>
    public static async Task<int> RunAsync(IAccountService service, ITerminal terminal, SessionSecrets secrets, Redactor redactor, CancellationToken cancellationToken)
    {
        string? replacing = null;
        if (secrets.HasSession)
        {
            if (!await EndedOnServerAsync(service, secrets, cancellationToken).ConfigureAwait(false))
            {
                terminal.WriteLine("You're already signed in. The saved sign-in details were kept.");
                return Protocol.ExitCode(ResultClass.Refused);
            }

            if (secrets.Content.UserId is not { } userId)
            {
                terminal.WriteLine("The saved sign-in has expired, but the account name is missing. The saved details were kept.");
                return Protocol.ExitCode(ResultClass.Refused);
            }

            replacing = userId;
            terminal.WriteLine("Your sign-in has expired. Sign in again with the same account. The saved details will be replaced only after you sign in successfully.");
        }

        // The address carries the one-time key that opens what the browser sends back, so anyone who read it from a log
        // before the sign-in completed could take the session; it is shown only where nothing keeps it.
        if (!terminal.ReachesOnlyAPerson)
        {
            terminal.WriteLine("Open sign-in in a terminal using the launcher. The sign-in link contains a private key and must stay out of files, pipes and logs.");
            return Protocol.ExitCode(ResultClass.Refused);
        }

        terminal.WriteLine(ClientIdentity.Disclaimer);
        await using var staging = new StagingCacheRepository();
        IAccountSession? session = null;
        try
        {
            var pending = await service.BeginBrowserSignInAsync(cancellationToken).ConfigureAwait(false);
            redactor.Register(pending.Address);
            terminal.WriteLine("Open this link in a browser on this or another device, then sign in to Proton:");
            terminal.WriteToPerson(pending.Address);
            terminal.WriteLine("Keep this link private. It contains a one-time sign-in key. Waiting for you to finish signing in.");

            session = await pending.CompleteAsync(staging, cancellationToken).ConfigureAwait(false);
            var keys = await session.UnlockKeysAsync(cancellationToken).ConfigureAwait(false);
            if (keys == 0)
            {
                throw new InvalidOperationException("Couldn't unlock the default email address's encryption keys with the sign-in details Proton returned");
            }

            var grant = await session.GrantAsync(cancellationToken).ConfigureAwait(false);
            if (replacing is not null && grant.UserId != replacing)
            {
                throw new InvalidOperationException("You signed in with a different account. The saved account details were kept");
            }

            var content = secrets.Content with
            {
                SessionId = grant.SessionId,
                AccessToken = grant.AccessToken,
                RefreshToken = grant.RefreshToken,
                Username = grant.Username,
                UserId = grant.UserId,
                Scopes = grant.Scopes,
                ClientId = secrets.Content.ClientId ?? Guid.NewGuid().ToString("N"),
                AccountCache = new Dictionary<string, byte[]>(staging.Entries, StringComparer.Ordinal),
                AccountCacheFormat = staging.Format,
            };

            if (secrets.Replace(content) != SessionDurability.Durable)
            {
                throw new IOException("Couldn't save the sign-in details. This sign-in would be lost when the command ends");
            }

            terminal.WriteLine($"Signed in as {grant.Username}. {keys} address {(keys == 1 ? "key opens" : "keys open")} and the sign-in details are saved.");
            return Protocol.ExitCode(ResultClass.Completed);
        }
        catch (OperationCanceledException)
        {
            // Nothing below has stored the session, so one the server issued would otherwise stay open there until it expires.
            await EndQuietlyAsync(session).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            await EndQuietlyAsync(session).ConfigureAwait(false);
            terminal.WriteLine($"Couldn't sign in. Nothing was saved: {redactor.Redact(FailureText.Describe(exception))}");
            return Protocol.ExitCode(ResultClass.Failed);
        }
    }

    /// <summary>
    /// Whether Proton has ended the stored session: it is resumed and asked to refresh its scopes, and only Proton
    /// refusing the session counts. A session that works keeps any tokens it refreshed on the way, and a check that fails
    /// for any other reason proves nothing, so neither counts as ended.
    /// </summary>
    private static async Task<bool> EndedOnServerAsync(IAccountService service, SessionSecrets secrets, CancellationToken cancellationToken)
    {
        var session = service.ResumeSession(secrets.Content, secrets.AccountCache());
        var ended = false;
        session.TokensRefreshed += (access, refresh) => secrets.Rotate(access, refresh);
        session.Ended += () => ended = true;
        try
        {
            await session.RefreshScopesAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ended;
        }
    }

    private static async Task EndQuietlyAsync(IAccountSession? session)
    {
        if (session is null)
        {
            return;
        }

        try
        {
            await session.EndAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException or Proton.Sdk.Api.ProtonApiException)
        {
            // The session could not be ended on the server; it expires there on its own and nothing local holds it.
        }
    }
}

/// <summary>
/// Resumes the stored session and proves it still works: an authenticated request, which refreshes the tokens if the
/// service asks for it, and the account's keys unlocked with the stored passphrases. Tokens refreshed on the way are
/// written to the store before the check reports success.
/// </summary>
public static class SessionCheck
{
    public static async Task<int> RunAsync(IAccountService service, ITerminal terminal, SessionSecrets secrets, Redactor redactor, CancellationToken cancellationToken)
    {
        if (!secrets.HasSession)
        {
            terminal.WriteLine("You're signed out. Sign in to continue.");
            return Protocol.ExitCode(ResultClass.Refused);
        }

        var session = service.ResumeSession(secrets.Content, secrets.AccountCache());
        var durability = SessionDurability.Durable;
        var ended = false;
        session.TokensRefreshed += (access, refresh) => durability = secrets.Rotate(access, refresh);
        session.Ended += () => ended = true;
        try
        {
            await session.RefreshScopesAsync(cancellationToken).ConfigureAwait(false);
            var keys = await session.UnlockKeysAsync(cancellationToken).ConfigureAwait(false);
            if (durability == SessionDurability.AtRisk)
            {
                terminal.WriteLine("You're signed in, but the updated sign-in details couldn't be saved. The sign-in may be lost if the service stops.");
                return Protocol.ExitCode(ResultClass.Failed);
            }

            terminal.WriteLine($"Signed in as {secrets.Content.Username}. {keys} address {(keys == 1 ? "key opens" : "keys open")} with the saved details.");
            return Protocol.ExitCode(ResultClass.Completed);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            terminal.WriteLine(ended
                ? "Proton Drive rejected the saved sign-in. Sign in again."
                : $"Couldn't check the saved sign-in: {redactor.Redact(exception.Message)}");
            return Protocol.ExitCode(ResultClass.Failed);
        }
    }
}

/// <summary>Standard output of the controlling terminal.</summary>
internal sealed class ConsoleTerminal : ITerminal
{
    public void WriteLine(string text) => Console.Out.WriteLine(text);

    /// <summary>Writes past the process's redaction, to the standard output it started with; nothing but the sign-in address does.</summary>
    public void WriteToPerson(string text) => RedactedOutput.WriteToPerson(text);

    /// <summary>Gets whether standard output is a terminal, which is the only place the process's output reaches a person and is not kept.</summary>
    public bool ReachesOnlyAPerson => !Console.IsOutputRedirected;
}
