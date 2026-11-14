using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DriveLinux.Service.Remote;
using Proton.Drive.Sdk.Account;
using Proton.Drive.Sdk.Account.Authentication;
using Proton.Drive.Sdk.Account.Http;
using Proton.Drive.Sdk.Account.Users;
using Proton.Sdk.Caching;
using Proton.Sdk.Telemetry;

namespace DriveLinux.Service.Sessions;

/// <summary>How long a browser sign-in waits before its first look, between looks, and in all.</summary>
/// <remarks>The defaults are those of Proton's own command line, so the selector is polled no harder than Proton's client polls it.</remarks>
internal sealed record BrowserSignInTiming(TimeSpan FirstLook, TimeSpan BetweenLooks, TimeSpan Limit)
{
    public static readonly BrowserSignInTiming Default = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10));
}

/// <summary>
/// The account service through the official SDK's account module, identified by <see cref="ClientIdentity.AppVersion"/>.
/// A sign-in is a session fork completed in a browser, the route of Proton's own command line: the account page signs
/// the person in and hands this client a child session with the account's key password, sealed under a key that only
/// ever travels in the address's fragment.
/// </summary>
/// <param name="interceptor">
/// A handler placed in front of every request this service and its sessions send. It is empty in service; tests give
/// one that answers the requests itself, so nothing leaves the machine. A session's requests pass through
/// <see cref="ResponseBound"/> first, so whatever answers them is bounded.
/// </param>
/// <param name="timing">How long a browser sign-in waits before its first look, between looks and in all; Proton's command line's unless given.</param>
internal sealed class ProtonAccountService(Func<DelegatingHandler>? interceptor = null, BrowserSignInTiming? timing = null) : IAccountService
{
    /// <summary>The Drive API host the SDK's account module itself addresses.</summary>
    public static readonly Uri ApiBaseUrl = new("https://drive-api.proton.me/");

    /// <summary>Proton's account page, which completes a forked sign-in.</summary>
    public const string AccountPage = "https://account.proton.me/desktop/login?app=drive&pv=3";

    private readonly BrowserSignInTiming _timing = timing ?? BrowserSignInTiming.Default;

    public async Task<IBrowserSignIn> BeginBrowserSignInAsync(CancellationToken cancellationToken)
    {
        var http = ForkClient(interceptor);
        try
        {
            using var response = await http.GetAsync("auth/v4/sessions/forks", cancellationToken).ConfigureAwait(false);
            using var body = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
            var selector = Text(body.RootElement, "Selector");
            var userCode = Text(body.RootElement, "UserCode");
            var key = RandomNumberGenerator.GetBytes(32);
            var payload = $"0:{userCode}:{Convert.ToBase64String(key)}:{ClientIdentity.AuthClientId}";
            return new BrowserSignIn(this, http, selector, key, $"{AccountPage}#payload={Uri.EscapeDataString(payload)}");
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    public IAccountSession ResumeSession(SessionContent content, ICacheRepository secretCache) =>
        new ProtonAccountSession(
            ResumeApiSession(content, secretCache),
            content.Username ?? throw new InvalidOperationException("The saved sign-in details are missing the account name"));

    /// <summary>The stored session as the SDK's own session object, for the Drive client.</summary>
    internal ProtonApiSession ResumeApiSession(SessionContent content, ICacheRepository secretCache) =>
        Resume(
            content.SessionId ?? throw new InvalidOperationException("The saved sign-in details are missing the session identifier"),
            content.UserId ?? throw new InvalidOperationException("The saved sign-in details are missing the account identifier"),
            content.AccessToken ?? throw new InvalidOperationException("The saved sign-in details are missing the access token"),
            content.RefreshToken ?? throw new InvalidOperationException("The saved sign-in details are missing the refresh token"),
            content.Scopes ?? [],
            secretCache);

    /// <summary>
    /// The only client the fork's two unauthenticated requests travel through: the SDK's own certificate pin check over
    /// an otherwise valid chain, the client's application version, and the same bound on every answer the session's own
    /// requests carry, so an answer that never ends fails the sign-in rather than filling its memory. The SDK keeps the
    /// pin check internal, so it is reached by name; if it cannot be found the sign-in refuses rather than sending a
    /// session's tokens over an unpinned connection.
    /// </summary>
    internal static HttpClient ForkClient(Func<DelegatingHandler>? interceptor)
    {
        var bound = new ResponseBound(interceptor?.Invoke()) { InnerHandler = PinnedSockets() };
        var client = new HttpClient(bound) { BaseAddress = ApiBaseUrl, Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Add("x-pm-appversion", ClientIdentity.AppVersion);
        return client;
    }

    /// <summary>A connection handler that accepts only a valid chain whose certificate passes the SDK's pin check.</summary>
    internal static SocketsHttpHandler PinnedSockets()
    {
        var validate = SdkCertificateCheck() ?? throw new InvalidOperationException(
            "Couldn't check Proton's certificate. No sign-in request was sent");
        var sockets = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        sockets.SslOptions.RemoteCertificateValidationCallback = (_, certificate, chain, errors) => errors == SslPolicyErrors.None && validate(certificate, chain);
        return sockets;
    }

    /// <summary>The account module's pin check: true only for a certificate whose public key is one Proton publishes.</summary>
    internal static Func<X509Certificate?, X509Chain?, bool>? SdkCertificateCheck() =>
        typeof(ProtonApiSession).Assembly
            .GetType("Proton.Drive.Sdk.Account.Http.TlsRemoteCertificateValidator")?
            .GetMethod("Validate", BindingFlags.Public | BindingFlags.Static, [typeof(X509Certificate), typeof(X509Chain)])?
            .CreateDelegate<Func<X509Certificate?, X509Chain?, bool>>();

    /// <summary>
    /// Opens the fork's payload: a 12-byte nonce, the ciphertext and a 16-byte tag, sealed with AES-256-GCM under the
    /// address's key with <c>fork</c> as associated data, holding JSON whose <c>keyPassword</c> opens the user keys.
    /// </summary>
    internal static byte[] OpenKeyPassword(string payload, byte[] key)
    {
        var blob = Convert.FromBase64String(payload);
        if (blob.Length < 12 + 16)
        {
            throw new InvalidOperationException("The encrypted sign-in response is too short to open");
        }

        var plain = new byte[blob.Length - 12 - 16];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(12, plain.Length), blob.AsSpan(blob.Length - 16), plain, "fork"u8);
            using var document = JsonDocument.Parse(plain);
            return document.RootElement.TryGetProperty("keyPassword", out var value) && value.ValueKind == JsonValueKind.String
                ? Encoding.UTF8.GetBytes(value.GetString()!)
                : throw new InvalidOperationException("Proton's encrypted sign-in response is missing the encryption-key password");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// The SDK's session over the stored tokens. Every request it sends, its tokens among them, goes over the account
    /// module's connection pinned to the keys Proton publishes: the strict policy is named rather than left to the SDK's
    /// default, so no change of that default can open the connection to any certificate a trusted authority issued.
    /// </summary>
    private ProtonApiSession Resume(string sessionId, string userId, string accessToken, string refreshToken, IEnumerable<string> scopes, ICacheRepository secretCache) =>
        ProtonApiSession.Resume(
            (SessionId)sessionId,
            username: string.Empty,
            (UserId)userId,
            accessToken,
            refreshToken,
            scopes,
            isWaitingForSecondFactorCode: false,
            PasswordMode.Single,
            accountBaseUrl: null,
            ClientIdentity.AppVersion,
            new ProtonClientOptions
            {
                CacheRepository = secretCache,
                CustomHttpMessageHandlerFactory = () => new ResponseBound(interceptor?.Invoke()),
                TlsPolicy = ProtonClientTlsPolicy.Strict,
            });

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonDocument? body = null;
        try
        {
            body = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
        }

        if (response.IsSuccessStatusCode && body is not null)
        {
            return body;
        }

        var reason = body is not null && body.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.String
            ? error.GetString()
            : response.ReasonPhrase;
        var code = body is not null && body.RootElement.TryGetProperty("Code", out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;
        body?.Dispose();
        throw new HttpRequestException($"Proton returned HTTP {(int)response.StatusCode}, error {code}: {reason}", null, response.StatusCode);
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : throw new InvalidOperationException($"Proton's reply is missing {name}");

    /// <summary>One open fork: polled until the browser completes it, then turned into a session with its key password applied.</summary>
    private sealed class BrowserSignIn(ProtonAccountService service, HttpClient http, string selector, byte[] key, string address) : IBrowserSignIn
    {
        public string Address { get; } = address;

        public async Task<IAccountSession> CompleteAsync(ICacheRepository secretCache, CancellationToken cancellationToken)
        {
            try
            {
                using var fork = await WaitAsync(cancellationToken).ConfigureAwait(false);
                var root = fork.RootElement;
                var session = service.Resume(
                    Text(root, "UID"),
                    Text(root, "UserID"),
                    Text(root, "AccessToken"),
                    Text(root, "RefreshToken"),
                    root.TryGetProperty("Scopes", out var scopes) && scopes.ValueKind == JsonValueKind.Array
                        ? [.. scopes.EnumerateArray().Select(scope => scope.GetString() ?? string.Empty)]
                        : [],
                    secretCache);
                try
                {
                    var keyPassword = OpenKeyPassword(Text(root, "Payload"), key);
                    try
                    {
                        var user = await UserAsync(session, cancellationToken).ConfigureAwait(false);
                        foreach (var keyId in user.KeyIds)
                        {
                            await session.SetAccountKeyPassphraseAsync(keyId, keyPassword, cancellationToken).ConfigureAwait(false);
                        }

                        return new ProtonAccountSession(session, user.Name);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(keyPassword);
                    }
                }
                catch
                {
                    // Nothing else holds the session yet, a stop included: ending it uses no token of the caller's.
                    await new ProtonAccountSession(session, string.Empty).EndQuietlyAsync().ConfigureAwait(false);
                    throw;
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                http.Dispose();
            }
        }

        /// <summary>
        /// Looks at the selector until the browser completes it. Proton answers 422 until then, as its own command line
        /// expects; any other refusal ends the sign-in, and so does the limit.
        /// </summary>
        private async Task<JsonDocument> WaitAsync(CancellationToken cancellationToken)
        {
            var timing = service._timing;
            var deadline = DateTimeOffset.UtcNow + timing.Limit;
            await Task.Delay(timing.FirstLook, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                using var response = await http.GetAsync($"auth/v4/sessions/forks/{Uri.EscapeDataString(selector)}", cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.UnprocessableEntity)
                {
                    return await ReadAsync(response, cancellationToken).ConfigureAwait(false);
                }

                if (DateTimeOffset.UtcNow + timing.BetweenLooks > deadline)
                {
                    throw new TimeoutException($"Sign-in wasn't completed in the browser within {timing.Limit.TotalMinutes:0} minutes");
                }

                await Task.Delay(timing.BetweenLooks, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>The account's name and the identifiers of its user keys, read through the forked session.</summary>
        private static async Task<(string Name, IReadOnlyList<string> KeyIds)> UserAsync(ProtonApiSession session, CancellationToken cancellationToken)
        {
            using var client = session.CreateHttpClientFactory(session.AccountBaseUrl).CreateClient();
            using var response = await client.GetAsync("core/v4/users", cancellationToken).ConfigureAwait(false);
            using var body = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
            if (!body.RootElement.TryGetProperty("User", out var user) || user.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("Proton's reply is missing the account details");
            }

            if (Text(user, "ID") != session.UserId.ToString())
            {
                throw new InvalidOperationException("The account signed in doesn't match the account named by this sign-in request");
            }

            var name = user.TryGetProperty("Email", out var email) && email.GetString() is { Length: > 0 } address ? address : Text(user, "Name");
            var keyIds = user.TryGetProperty("Keys", out var keys) && keys.ValueKind == JsonValueKind.Array
                ? keys.EnumerateArray().Select(entry => Text(entry, "ID")).ToArray()
                : [];
            return keyIds.Length > 0 ? (name, keyIds) : throw new InvalidOperationException("This account has no encryption keys to unlock");
        }
    }
}

/// <summary>One SDK session behind the host's account-session interface, under the account name it was signed in with.</summary>
internal sealed class ProtonAccountSession(ProtonApiSession session, string username) : IAccountSession
{
    public event Action<string, string>? TokensRefreshed
    {
        add => session.TokenCredential.TokensRefreshed += value;
        remove => session.TokenCredential.TokensRefreshed -= value;
    }

    public event Action? Ended
    {
        add => session.Ended += value;
        remove => session.Ended -= value;
    }

    public Task RefreshScopesAsync(CancellationToken cancellationToken) => session.RefreshScopesAsync(cancellationToken);

    /// <remarks>
    /// The SDK refreshes when it is handed the access token Proton refused, so the session's own access token is handed
    /// to it: the exchange then always reaches Proton, whether or not that token would still be accepted.
    /// </remarks>
    public async Task RefreshTokensAsync(CancellationToken cancellationToken)
    {
        var (accessToken, _) = await session.TokenCredential.GetTokensAsync(cancellationToken).ConfigureAwait(false);
        await session.TokenCredential.GetRefreshedAccessTokenAsync(accessToken, cancellationToken).ConfigureAwait(false);
    }

    /// <remarks>
    /// The unlocked keys are cached only in memory for this call, never in the session store or on disk.
    /// </remarks>
    public async Task<int> UnlockKeysAsync(CancellationToken cancellationToken)
    {
        using var unlocked = new InMemoryCacheRepository();
        var client = new ProtonAccountClient(session.CreateHttpClientFactory(), unlocked, session.SessionSecretCache, NullTelemetry.Instance);
        var address = await client.GetCurrentUserDefaultAddressAsync(cancellationToken).ConfigureAwait(false);
        var keys = await client.GetAddressPrivateKeysAsync(address.Id, cancellationToken).ConfigureAwait(false);
        return keys.Count;
    }

    public async Task<SessionGrant> GrantAsync(CancellationToken cancellationToken)
    {
        var (accessToken, refreshToken) = await session.TokenCredential.GetTokensAsync(cancellationToken).ConfigureAwait(false);
        return new SessionGrant(session.SessionId.ToString(), session.UserId.ToString(), username, accessToken, refreshToken, session.Scopes);
    }

    public Task EndAsync() => session.EndAsync();

    /// <summary>Ends the session on the server where it can; a session that cannot be ended expires there on its own.</summary>
    internal async Task EndQuietlyAsync()
    {
        try
        {
            await session.EndAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException or Proton.Sdk.Api.ProtonApiException)
        {
            // Nothing local holds the session, so a failure to end it leaves nothing behind here.
        }
    }
}
