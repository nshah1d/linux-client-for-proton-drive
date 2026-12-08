using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DriveLinux.Service.Control;
using DriveLinux.Service.Sessions;
using Proton.Drive.Sdk.Account.Http;
using Proton.Sdk.Caching;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// Signing an account in through the browser and checking the stored session. The flow runs against an account service
/// with the contract of the real one: the client says it is a third-party application before sending the person
/// anywhere, stores the whole session in one write only once the keys unlock, ends the session on the server when it
/// cannot finish, and saves refreshed tokens before a check reports success. The fork protocol itself runs through the
/// real service and the SDK's account module, with every request answered on this machine.
/// </summary>
public sealed partial class SignInTests
{
    private const string KeyPassword = "the-account-key-password-from-the-browser";
    private const string AccessToken = "access-token-from-the-service";
    private const string RefreshToken = "refresh-token-from-the-service";
    private const string Address = "https://account.proton.me/desktop/login?app=drive&pv=3#payload=0%3Acode%3Aone-time-key%3Aexternal-drive";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static BrowserSignInTiming Quick => new(TimeSpan.Zero, TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(2));

    [Fact]
    public async Task SignInStatesItIsThirdPartyFirstAndStoresTheWholeSessionInOneWrite()
    {
        using var place = new Place();
        var (secrets, key) = Secrets(place);
        var service = new FakeAccountService();
        var terminal = new RecordingTerminal();

        var exit = await SignInFlow.RunAsync(service, terminal, secrets, new Redactor(), Cancel);

        Assert.Equal(Protocol.ExitCode(ResultClass.Completed), exit);
        Assert.Equal(ClientIdentity.Disclaimer, terminal.Lines[0]);
        Assert.Equal(1, service.Begun);
        Assert.True(terminal.Lines.IndexOf(Address) > 0);
        Assert.Equal([Address], terminal.PersonLines);

        var stored = Store(place, key).Open()!;
        Assert.Equal((AccessToken, RefreshToken, "me@example.com", "user-1"), (stored.AccessToken, stored.RefreshToken, stored.Username, stored.UserId));
        Assert.Equal(Encoding.UTF8.GetBytes(KeyPassword), stored.AccountCache["account:passphrase:key-1"]);
        Assert.Equal(FakeAccountService.Format, stored.AccountCacheFormat);
        Assert.NotNull(stored.ClientId);
        Assert.Equal(0, service.Session!.EndsOnServer);
    }

    /// <summary>A session the server has already issued is ended when the sign-in is cancelled before it is stored, so none is left open there.</summary>
    [Fact]
    public async Task ASignInCancelledAfterTheServerIssuedItsSessionEndsThatSession()
    {
        using var place = new Place();
        var (secrets, _) = Secrets(place);
        using var cancel = new CancellationTokenSource();
        FakeSession? issued = null;
        var service = new FakeAccountService
        {
            BeforeGrant = session =>
            {
                issued = session;
                cancel.Cancel();
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SignInFlow.RunAsync(service, new RecordingTerminal(), secrets, new Redactor(), cancel.Token));

        Assert.Equal(1, issued!.EndsOnServer);
    }

    /// <summary>
    /// A sign-in whose output does not reach only a person, as a pipe, a file or a log would keep it, is refused before any
    /// sign-in begins, so no one-time address is ever written where it could be read later.
    /// </summary>
    [Fact]
    public async Task SignInWhoseOutputWouldBeKeptIsRefusedBeforeAnyAddressExists()
    {
        using var place = new Place();
        var (secrets, _) = Secrets(place);
        var service = new FakeAccountService();
        var terminal = new RecordingTerminal { ReachesOnlyAPerson = false };

        var exit = await SignInFlow.RunAsync(service, terminal, secrets, new Redactor(), Cancel);

        Assert.Equal(Protocol.ExitCode(ResultClass.Refused), exit);
        Assert.Equal(0, service.Begun);
        Assert.Empty(terminal.PersonLines);
        Assert.DoesNotContain(terminal.Lines, line => line.Contains("one-time-key", StringComparison.Ordinal));
    }

    /// <summary>A browser sign-in that does not complete, by refusal or by running out of time, stores nothing.</summary>
    [Fact]
    public async Task BrowserSignInThatDoesNotCompleteStoresNothing()
    {
        using var place = new Place();
        var (secrets, _) = Secrets(place);
        var terminal = new RecordingTerminal();

        var exit = await SignInFlow.RunAsync(new FakeAccountService { FailCompletion = true }, terminal, secrets, new Redactor(), Cancel);

        Assert.Equal(Protocol.ExitCode(ResultClass.Failed), exit);
        Assert.False(File.Exists(Path.Combine(place.State, "session.store")));
        Assert.StartsWith("Couldn't sign in. Nothing was saved", terminal.Lines[^1], StringComparison.Ordinal);
    }

    /// <summary>Keys that do not open with the key password the browser returned end the session on the server and store nothing.</summary>
    [Fact]
    public async Task KeysThatDoNotOpenEndTheSessionAndStoreNothing()
    {
        using var place = new Place();
        var (secrets, _) = Secrets(place);
        var service = new FakeAccountService { KeysOpen = 0 };
        var terminal = new RecordingTerminal();

        var exit = await SignInFlow.RunAsync(service, terminal, secrets, new Redactor(), Cancel);

        Assert.Equal(Protocol.ExitCode(ResultClass.Failed), exit);
        Assert.False(File.Exists(Path.Combine(place.State, "session.store")));
        Assert.Equal(1, service.Session!.EndsOnServer);
        Assert.StartsWith("Couldn't sign in. Nothing was saved", terminal.Lines[^1], StringComparison.Ordinal);
    }

    /// <summary>A store that cannot take the session ends it on the server rather than claiming a sign-in a restart would lose.</summary>
    [Fact]
    public async Task StoreThatCannotTakeTheSessionEndsItAndClaimsNothing()
    {
        using var place = new Place();
        var (secrets, _, store) = SecretsWithStore(place);
        store.WriteFault = () => true;
        var service = new FakeAccountService();
        var terminal = new RecordingTerminal();

        var exit = await SignInFlow.RunAsync(service, terminal, secrets, new Redactor(), Cancel);

        Assert.Equal(Protocol.ExitCode(ResultClass.Failed), exit);
        Assert.Equal(1, service.Session!.EndsOnServer);
        Assert.DoesNotContain(terminal.Lines, line => line.StartsWith("Signed in", StringComparison.Ordinal));
    }

    /// <summary>
    /// A stored session that still works, or that cannot be proved either way, is never replaced by a sign-in, and no
    /// sign-in is begun.
    /// </summary>
    [Fact]
    public async Task StoredSessionThatHasNotEndedIsNeverReplaced()
    {
        foreach (var service in new[] { new FakeAccountService(), new FakeAccountService { FailCheckWith = "The network is unreachable" } })
        {
            using var place = new Place();
            var (secrets, _) = Secrets(place);
            secrets.Rotate(AccessToken, RefreshToken);
            var terminal = new RecordingTerminal();

            var exit = await SignInFlow.RunAsync(service, terminal, secrets, new Redactor(), Cancel);

            Assert.Equal(Protocol.ExitCode(ResultClass.Refused), exit);
            Assert.Equal(0, service.Begun);
            Assert.Equal((AccessToken, RefreshToken), (secrets.Content.AccessToken, secrets.Content.RefreshToken));
        }
    }

    /// <summary>
    /// A stored session Proton has ended, as a revoked one is, is replaced by a new sign-in of the same
    /// user once that sign-in succeeds, keeping the client identifier the SDK knows its drafts by.
    /// </summary>
    [Fact]
    public async Task EndedSessionIsReplacedByANewSignInOfTheSameUser()
    {
        using var place = new Place();
        var (secrets, _) = Secrets(place);
        Assert.Equal(Protocol.ExitCode(ResultClass.Completed), await SignInFlow.RunAsync(new FakeAccountService(), new RecordingTerminal(), secrets, new Redactor(), Cancel));
        var clientId = secrets.Content.ClientId;
        var terminal = new RecordingTerminal();

        var again = new FakeAccountService { EndedOnCheck = true, GrantTokens = ("access-after-revocation", "refresh-after-revocation") };
        var exit = await SignInFlow.RunAsync(again, terminal, secrets, new Redactor(), Cancel);

        Assert.Equal(Protocol.ExitCode(ResultClass.Completed), exit);
        Assert.Equal(1, again.Begun);
        Assert.Equal(("access-after-revocation", "refresh-after-revocation", "user-1", clientId), (secrets.Content.AccessToken, secrets.Content.RefreshToken, secrets.Content.UserId, secrets.Content.ClientId));
        Assert.Contains(terminal.Lines, line => line.StartsWith("Your sign-in has expired", StringComparison.Ordinal));
    }

    /// <summary>
    /// A sign-in of another user never replaces an ended session, so one account's session is never
    /// put over another's roots and caches; the new session is ended on the server and nothing is stored.
    /// </summary>
    [Fact]
    public async Task EndedSessionIsNeverReplacedByAnotherUser()
    {
        using var place = new Place();
        var (secrets, _) = Secrets(place);
        Assert.Equal(Protocol.ExitCode(ResultClass.Completed), await SignInFlow.RunAsync(new FakeAccountService(), new RecordingTerminal(), secrets, new Redactor(), Cancel));
        var before = (secrets.Content.AccessToken, secrets.Content.RefreshToken, secrets.Content.UserId);

        var other = new FakeAccountService { EndedOnCheck = true, GrantUserId = "user-2", GrantTokens = ("access-of-another", "refresh-of-another") };
        var exit = await SignInFlow.RunAsync(other, new RecordingTerminal(), secrets, new Redactor(), Cancel);

        Assert.Equal(Protocol.ExitCode(ResultClass.Failed), exit);
        Assert.Equal(before, (secrets.Content.AccessToken, secrets.Content.RefreshToken, secrets.Content.UserId));
        Assert.Equal(1, other.Session!.EndsOnServer);
    }

    /// <summary>A check resumes the stored session with the stored passphrases, and refreshed tokens are on storage before it reports success.</summary>
    [Fact]
    public async Task CheckSavesRefreshedTokensAndProvesTheKeys()
    {
        using var place = new Place();
        var (secrets, key) = Secrets(place);
        await SignInFlow.RunAsync(new FakeAccountService(), new RecordingTerminal(), secrets, new Redactor(), Cancel);
        var service = new FakeAccountService { RefreshOnCheck = ("access-after-refresh", "refresh-after-refresh") };
        var terminal = new RecordingTerminal();

        var exit = await SessionCheck.RunAsync(service, terminal, new SessionSecrets(Store(place, key)), new Redactor(), Cancel);

        Assert.Equal(Protocol.ExitCode(ResultClass.Completed), exit);
        Assert.Equal(Encoding.UTF8.GetBytes(KeyPassword), service.Session!.PassphraseSeen);
        var stored = Store(place, key).Open()!;
        Assert.Equal(("access-after-refresh", "refresh-after-refresh"), (stored.AccessToken, stored.RefreshToken));
    }

    /// <summary>
    /// The stored session is proved alive only by Proton issuing new tokens for its refresh token, and those tokens are on
    /// storage before the proof is given. A refusal proves it ended, as no stored session does; a failed exchange, which
    /// hands back the tokens already held, proves nothing and stores nothing.
    /// </summary>
    [Fact]
    public async Task StoredSessionIsProvedOnlyByAnExchangeOfItsRefreshToken()
    {
        using var place = new Place();
        var (secrets, key) = Secrets(place);
        Assert.Equal(StoredSessionProof.Ended, await StoredSessionCheck.RunAsync(new FakeAccountService(), secrets, Cancel));
        await SignInFlow.RunAsync(new FakeAccountService(), new RecordingTerminal(), secrets, new Redactor(), Cancel);

        Assert.Equal(StoredSessionProof.Unproved, await StoredSessionCheck.RunAsync(new FakeAccountService { FailCheckWith = "The network is unreachable" }, new SessionSecrets(Store(place, key)), Cancel));
        Assert.Equal(StoredSessionProof.Unproved, await StoredSessionCheck.RunAsync(new FakeAccountService(), new SessionSecrets(Store(place, key)), Cancel));
        var unchanged = Store(place, key).Open()!;
        Assert.Equal((AccessToken, RefreshToken), (unchanged.AccessToken, unchanged.RefreshToken));

        var exchanged = new FakeAccountService { RefreshOnCheck = ("access-after-exchange", "refresh-after-exchange") };
        Assert.Equal(StoredSessionProof.Alive, await StoredSessionCheck.RunAsync(exchanged, new SessionSecrets(Store(place, key)), Cancel));
        var stored = Store(place, key).Open()!;
        Assert.Equal(("access-after-exchange", "refresh-after-exchange"), (stored.AccessToken, stored.RefreshToken));

        Assert.Equal(StoredSessionProof.Ended, await StoredSessionCheck.RunAsync(new FakeAccountService { EndedOnCheck = true }, new SessionSecrets(Store(place, key)), Cancel));
    }

    /// <summary>
    /// A proof Proton refuses hands on what Proton answered, its HTTP status, API code and message, and still reads the
    /// refusal from the session's end rather than from the answer; a proof that succeeds hands on nothing.
    /// </summary>
    [Fact]
    public async Task RefusedProofHandsOnProtonsAnswer()
    {
        using var place = new Place();
        var (secrets, key) = Secrets(place);
        await SignInFlow.RunAsync(new FakeAccountService(), new RecordingTerminal(), secrets, new Redactor(), Cancel);

        var answers = new List<string>();
        var refused = new FakeAccountService { RefusedWith = new Proton.Sdk.Api.ProtonApiException("Invalid refresh token", 400, 10013) };
        Assert.Equal(StoredSessionProof.Ended, await StoredSessionCheck.RunAsync(refused, new SessionSecrets(Store(place, key)), Cancel, answers.Add));
        Assert.Equal(["HTTP 400, code 10013: Invalid refresh token"], answers);

        var unreachable = new FakeAccountService { FailCheckWith = "The network is unreachable" };
        Assert.Equal(StoredSessionProof.Unproved, await StoredSessionCheck.RunAsync(unreachable, new SessionSecrets(Store(place, key)), Cancel, answers.Add));
        Assert.Equal("InvalidOperationException: The network is unreachable", answers[^1]);

        var accepted = new FakeAccountService { RefreshOnCheck = ("access-after-exchange", "refresh-after-exchange") };
        Assert.Equal(StoredSessionProof.Alive, await StoredSessionCheck.RunAsync(accepted, new SessionSecrets(Store(place, key)), Cancel, answers.Add));
        Assert.Equal(2, answers.Count);
    }

    /// <summary>A check of a session the server has ended says so; a check with no session asks for a sign-in.</summary>
    [Fact]
    public async Task CheckReportsAnEndedSessionAndAMissingOne()
    {
        using var place = new Place();
        var (secrets, key) = Secrets(place);
        var missing = new RecordingTerminal();
        Assert.Equal(Protocol.ExitCode(ResultClass.Refused), await SessionCheck.RunAsync(new FakeAccountService(), missing, secrets, new Redactor(), Cancel));

        await SignInFlow.RunAsync(new FakeAccountService(), new RecordingTerminal(), secrets, new Redactor(), Cancel);
        var terminal = new RecordingTerminal();
        var exit = await SessionCheck.RunAsync(new FakeAccountService { EndedOnCheck = true }, terminal, new SessionSecrets(Store(place, key)), new Redactor(), Cancel);

        Assert.Equal(Protocol.ExitCode(ResultClass.Failed), exit);
        Assert.Equal("Proton Drive rejected the saved sign-in. Sign in again.", terminal.Lines[^1]);
    }

    /// <summary>
    /// The sign-in address is shown once, where the person needs it, and never again: a failure that repeats it is
    /// redacted, and no token appears in anything either command writes.
    /// </summary>
    [Fact]
    public async Task NoSecretAppearsInTheOutput()
    {
        using var place = new Place();
        var (secrets, key) = Secrets(place);
        var failed = new RecordingTerminal();
        await SignInFlow.RunAsync(new FakeAccountService { FailCompletion = true, FailureNamesTheAddress = true }, failed, secrets, new Redactor(), Cancel);
        Assert.Single(failed.Lines, line => line.Contains(Address, StringComparison.Ordinal));
        Assert.Contains(Redactor.Mask, failed.Lines[^1], StringComparison.Ordinal);

        var terminal = new RecordingTerminal();
        await SignInFlow.RunAsync(new FakeAccountService(), terminal, secrets, new Redactor(), Cancel);
        var failing = new RecordingTerminal();
        var checkRedactor = new Redactor();
        await SessionCheck.RunAsync(new FakeAccountService { FailCheckWith = $"rejected {AccessToken} for {RefreshToken}" }, failing, new SessionSecrets(new SessionStore(Path.Combine(place.State, "session.store"), key, "test", checkRedactor)), checkRedactor, Cancel);

        foreach (var line in terminal.Lines.Concat(failing.Lines))
        {
            Assert.DoesNotContain(KeyPassword, line, StringComparison.Ordinal);
            Assert.DoesNotContain(AccessToken, line, StringComparison.Ordinal);
            Assert.DoesNotContain(RefreshToken, line, StringComparison.Ordinal);
        }

        Assert.Contains(Redactor.Mask, failing.Lines[^1], StringComparison.Ordinal);
    }

    /// <summary>
    /// The address sends the person to Proton's account page with the fork's user code, a fresh 256-bit key and the
    /// third-party client identifier, and Proton is asked under the client's own application version.
    /// </summary>
    [Fact]
    public async Task AddressCarriesTheUserCodeAOneTimeKeyAndTheThirdPartyClient()
    {
        var proton = new ProtonDouble();
        var service = new ProtonAccountService(proton.Handler, Quick);

        var first = await service.BeginBrowserSignInAsync(Cancel);
        var second = await service.BeginBrowserSignInAsync(Cancel);

        Assert.StartsWith(ProtonAccountService.AccountPage + "#payload=", first.Address, StringComparison.Ordinal);
        var parts = Payload(first.Address);
        Assert.Equal(["0", ProtonDouble.UserCode, parts[2], "external-drive"], parts);
        Assert.Equal(32, Convert.FromBase64String(parts[2]).Length);
        Assert.NotEqual(parts[2], Payload(second.Address)[2]);
        Assert.All(proton.Requests, request => Assert.Equal(ClientIdentity.AppVersion, request.AppVersion));
        Assert.Equal(("GET", "/auth/v4/sessions/forks"), (proton.Requests[0].Method, proton.Requests[0].Path));
    }

    /// <summary>
    /// The selector is looked at until the browser completes it; the session handed over is resumed through the account
    /// module, and the key password opened from the payload is given to every one of the account's user keys.
    /// </summary>
    [Fact]
    public async Task CompletedSignInGivesTheKeyPasswordToEveryUserKey()
    {
        var proton = new ProtonDouble { PendingLooks = 2, UserKeys = ["user-key-1", "user-key-2"] };
        var service = new ProtonAccountService(proton.Handler, Quick);
        var pending = await service.BeginBrowserSignInAsync(Cancel);
        proton.SealUnder(Convert.FromBase64String(Payload(pending.Address)[2]));
        await using var cache = new StagingCacheRepository();

        var session = await pending.CompleteAsync(cache, Cancel);
        var grant = await session.GrantAsync(Cancel);

        Assert.Equal(3, proton.Requests.Count(request => request.Path == $"/auth/v4/sessions/forks/{ProtonDouble.Selector}"));
        Assert.Equal(("session-1", "user-1", "me@example.com", AccessToken, RefreshToken), (grant.SessionId, grant.UserId, grant.Username, grant.AccessToken, grant.RefreshToken));
        Assert.Equal(["drive", "full"], grant.Scopes);
        Assert.Equal(Encoding.UTF8.GetBytes(KeyPassword), cache.Entries["account:passphrase:user-key-1"]);
        Assert.Equal(Encoding.UTF8.GetBytes(KeyPassword), cache.Entries["account:passphrase:user-key-2"]);
        Assert.Equal(0, proton.Ended);
    }

    /// <summary>A payload sealed under any key but the address's is refused, and the session handed over is ended on the server.</summary>
    [Fact]
    public async Task PayloadSealedUnderAnotherKeyIsRefusedAndTheSessionEnded()
    {
        var proton = new ProtonDouble();
        var service = new ProtonAccountService(proton.Handler, Quick);
        var pending = await service.BeginBrowserSignInAsync(Cancel);
        proton.SealUnder(RandomNumberGenerator.GetBytes(32));
        await using var cache = new StagingCacheRepository();

        await Assert.ThrowsAnyAsync<CryptographicException>(() => pending.CompleteAsync(cache, Cancel));

        Assert.Equal(1, proton.Ended);
        Assert.Empty(cache.Entries);
    }

    /// <summary>A stop while the fork is being completed, once Proton has issued the session, ends that session, as nothing else holds it yet.</summary>
    [Fact]
    public async Task AStopWhileCompletingTheForkEndsTheIssuedSession()
    {
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var proton = new ProtonDouble { BeforeUserAnswer = stopped.Cancel };
        var service = new ProtonAccountService(proton.Handler, Quick);
        var pending = await service.BeginBrowserSignInAsync(Cancel);
        proton.SealUnder(Convert.FromBase64String(Payload(pending.Address)[2]));
        await using var cache = new StagingCacheRepository();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.CompleteAsync(cache, stopped.Token));

        Assert.Equal(1, proton.Ended);
    }

    /// <summary>A session for a user other than the one the fork named is refused and ended.</summary>
    [Fact]
    public async Task SessionForAnotherUserIsRefusedAndEnded()
    {
        var proton = new ProtonDouble { UserIdAnswered = "someone-else" };
        var service = new ProtonAccountService(proton.Handler, Quick);
        var pending = await service.BeginBrowserSignInAsync(Cancel);
        proton.SealUnder(Convert.FromBase64String(Payload(pending.Address)[2]));
        await using var cache = new StagingCacheRepository();

        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.CompleteAsync(cache, Cancel));

        Assert.Equal(1, proton.Ended);
        Assert.Empty(cache.Entries);
    }

    /// <summary>A browser sign-in that never completes stops at its limit; one Proton refuses stops at once with Proton's reason.</summary>
    [Fact]
    public async Task SignInStopsAtItsLimitOrAtProtonsRefusal()
    {
        var waiting = new ProtonDouble { PendingLooks = int.MaxValue };
        var limited = new ProtonAccountService(waiting.Handler, new BrowserSignInTiming(TimeSpan.Zero, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(200)));
        var pending = await limited.BeginBrowserSignInAsync(Cancel);
        await using var cache = new StagingCacheRepository();
        await Assert.ThrowsAsync<TimeoutException>(() => pending.CompleteAsync(cache, Cancel));

        var refusing = new ProtonDouble { RefuseSelector = true };
        var refused = await new ProtonAccountService(refusing.Handler, Quick).BeginBrowserSignInAsync(Cancel);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => refused.CompleteAsync(cache, Cancel));
        Assert.Contains("Invalid selector", error.Message, StringComparison.Ordinal);
        Assert.Single(refusing.Requests, request => request.Path.StartsWith("/auth/v4/sessions/forks/", StringComparison.Ordinal));
        Assert.Empty(cache.Entries);
    }

    /// <summary>The fork's requests go only through the account module's own certificate pin check, which refuses a key Proton does not publish.</summary>
    [Fact]
    public void ForkRequestsUseTheSdkCertificatePinCheck()
    {
        var check = ProtonAccountService.SdkCertificateCheck();
        Assert.NotNull(check);

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=drive-api.proton.me", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var chain = new X509Chain();
        Assert.False(check(certificate, chain));

        using var sockets = ProtonAccountService.PinnedSockets();
        Assert.False(sockets.SslOptions.RemoteCertificateValidationCallback!(this, certificate, chain, System.Net.Security.SslPolicyErrors.None));
    }

    /// <summary>
    /// A resumed session sends its requests, its tokens among them, over the account module's connection pinned to the
    /// keys Proton publishes, whatever the SDK's default policy is.
    /// </summary>
    [Fact]
    public void AResumedSessionIsPinnedToProtonsKeys()
    {
        var stored = SessionContent.Fresh() with { SessionId = "session", AccessToken = "access", RefreshToken = "refresh", UserId = "user", Scopes = ["full"] };
        using var cache = new InMemoryCacheRepository();

        var session = new ProtonAccountService().ResumeApiSession(stored, cache);

        Assert.Equal(ProtonClientTlsPolicy.Strict, session.ClientConfiguration.TlsPolicy);
    }

    [Fact]
    public void AppVersionFollowsTheThirdPartyPattern() =>
        Assert.Matches(ThirdPartyAppVersion(), ClientIdentity.AppVersion);

    [GeneratedRegex(@"^external-drive-[a-z_]+@\d+\.\d+\.\d+(-(stable|beta|alpha))?(\+[0-9A-Za-z.]+)?$")]
    private static partial Regex ThirdPartyAppVersion();

    private static string[] Payload(string address) =>
        Uri.UnescapeDataString(address[(address.IndexOf("#payload=", StringComparison.Ordinal) + "#payload=".Length)..]).Split(':');

    private static SessionStore Store(Place place, byte[] key) => new(Path.Combine(place.State, "session.store"), key, "test", new Redactor());

    private static (SessionSecrets Secrets, byte[] Key) Secrets(Place place)
    {
        var (secrets, key, _) = SecretsWithStore(place);
        return (secrets, key);
    }

    private static (SessionSecrets Secrets, byte[] Key, SessionStore Store) SecretsWithStore(Place place)
    {
        Directory.CreateDirectory(place.State);
        var key = RandomNumberGenerator.GetBytes(32);
        var store = Store(place, key);
        return (new SessionSecrets(store), key, store);
    }

    /// <summary>Records every line written, in order.</summary>
    private sealed class RecordingTerminal : ITerminal
    {
        public List<string> Lines { get; } = [];

        /// <summary>The lines written past the process's redaction.</summary>
        public List<string> PersonLines { get; } = [];

        public bool ReachesOnlyAPerson { get; init; } = true;

        public void WriteLine(string text) => Lines.Add(text);

        public void WriteToPerson(string text)
        {
            Lines.Add(text);
            PersonLines.Add(text);
        }
    }

    /// <summary>
    /// An account service with the real one's contract: a sign-in shows an address and, when completed, gives the key
    /// password to the user key in the secret cache; unlocking reads it back; a resumed session may refresh its tokens or
    /// find itself ended.
    /// </summary>
    private sealed class FakeAccountService : IAccountService
    {
        public Action<FakeSession>? BeforeGrant { get; init; }

        public const string Format = "account-cache-v1";

        public int KeysOpen { get; init; } = 1;

        public bool FailCompletion { get; init; }

        public bool FailureNamesTheAddress { get; init; }

        public (string Access, string Refresh)? RefreshOnCheck { get; init; }

        public bool EndedOnCheck { get; init; }

        /// <summary>A refusal of the refresh as the SDK raises it: the session's end, then Proton's answer thrown.</summary>
        public Exception? RefusedWith { get; init; }

        public string? FailCheckWith { get; init; }

        public string GrantUserId { get; init; } = "user-1";

        public (string Access, string Refresh) GrantTokens { get; init; } = (AccessToken, RefreshToken);

        public int Begun { get; private set; }

        public FakeSession? Session { get; private set; }

        public Task<IBrowserSignIn> BeginBrowserSignInAsync(CancellationToken cancellationToken)
        {
            Begun++;
            return Task.FromResult<IBrowserSignIn>(new FakeBrowserSignIn(this));
        }

        public IAccountSession ResumeSession(SessionContent content, ICacheRepository secretCache)
        {
            Session = new FakeSession(this, content.Username!, secretCache);
            return Session;
        }

        private sealed class FakeBrowserSignIn(FakeAccountService service) : IBrowserSignIn
        {
            public string Address => SignInTests.Address;

            public async Task<IAccountSession> CompleteAsync(ICacheRepository secretCache, CancellationToken cancellationToken)
            {
                if (service.FailCompletion)
                {
                    throw new TimeoutException(service.FailureNamesTheAddress ? $"The browser sign-in at {Address} did not complete" : "The browser sign-in did not complete");
                }

                await secretCache.EnsureValueFormatVersionAsync(Format, cancellationToken);
                await secretCache.SetAsync("account:passphrase:key-1", Encoding.UTF8.GetBytes(KeyPassword), cancellationToken);
                service.Session = new FakeSession(service, "me@example.com", secretCache);
                return service.Session;
            }
        }
    }

    private sealed class FakeSession(FakeAccountService service, string username, ICacheRepository secretCache) : IAccountSession
    {
        public event Action<string, string>? TokensRefreshed;

        public event Action? Ended;

        public byte[]? PassphraseSeen { get; private set; }

        public int EndsOnServer { get; private set; }

        public Task RefreshScopesAsync(CancellationToken cancellationToken)
        {
            if (service.EndedOnCheck)
            {
                Ended?.Invoke();
                throw new InvalidOperationException("The refresh token is no longer valid");
            }

            if (service.FailCheckWith is { } message)
            {
                throw new InvalidOperationException(message);
            }

            if (service.RefreshOnCheck is { } pair)
            {
                TokensRefreshed?.Invoke(pair.Access, pair.Refresh);
            }

            return Task.CompletedTask;
        }

        public Task RefreshTokensAsync(CancellationToken cancellationToken)
        {
            if (service.RefusedWith is { } refusal)
            {
                Ended?.Invoke();
                throw refusal;
            }

            if (service.EndedOnCheck)
            {
                Ended?.Invoke();
                throw new InvalidOperationException("The refresh token is no longer valid");
            }

            if (service.FailCheckWith is { } message)
            {
                // The SDK reports the tokens it already held when an exchange fails for any other reason.
                TokensRefreshed?.Invoke(AccessToken, RefreshToken);
                throw new InvalidOperationException(message);
            }

            var (access, refresh) = service.RefreshOnCheck ?? (AccessToken, RefreshToken);
            TokensRefreshed?.Invoke(access, refresh);
            return Task.CompletedTask;
        }

        public async Task<int> UnlockKeysAsync(CancellationToken cancellationToken)
        {
            PassphraseSeen = await secretCache.TryGetAsync("account:passphrase:key-1", cancellationToken);
            return PassphraseSeen is null ? 0 : service.KeysOpen;
        }

        public Task<SessionGrant> GrantAsync(CancellationToken cancellationToken)
        {
            service.BeforeGrant?.Invoke(this);
            cancellationToken.ThrowIfCancellationRequested();
            return GrantedAsync();
        }

        private Task<SessionGrant> GrantedAsync() =>
            Task.FromResult(new SessionGrant("session-1", service.GrantUserId, username, service.GrantTokens.Access, service.GrantTokens.Refresh, ["drive"]));

        public Task EndAsync()
        {
            EndsOnServer++;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Proton's side of a browser sign-in, answered in front of the network: the fork selector, the selector looked at
    /// until the browser completes it, the user, and the session's end. The completed fork's payload is sealed the way the
    /// account page seals it, under the key the address carried.
    /// </summary>
    private sealed class ProtonDouble
    {
        public const string Selector = "selector-1";
        public const string UserCode = "USERCODE";

        private string? _payload;

        public int PendingLooks { get; init; }

        public IReadOnlyList<string> UserKeys { get; init; } = ["user-key-1"];

        public string UserIdAnswered { get; init; } = "user-1";

        public bool RefuseSelector { get; init; }

        public List<(string Method, string Path, string? AppVersion)> Requests { get; } = [];

        public int Ended { get; private set; }

        /// <summary>What happens as the user record is asked for, the first request made with the session the fork issued.</summary>
        public Action? BeforeUserAnswer { get; init; }

        public void SealUnder(byte[] key)
        {
            var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "default", keyPassword = KeyPassword }));
            var nonce = RandomNumberGenerator.GetBytes(12);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, cipher, tag, "fork"u8);
            _payload = Convert.ToBase64String([.. nonce, .. cipher, .. tag]);
        }

        public DelegatingHandler Handler() => new Answering(this);

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method.Method, path, request.Headers.TryGetValues("x-pm-appversion", out var values) ? values.Single() : null));
            if (path == "/core/v4/users")
            {
                BeforeUserAnswer?.Invoke();
            }

            var looks = Requests.Count(entry => entry.Path == $"/auth/v4/sessions/forks/{Selector}");
            return (request.Method.Method, path) switch
            {
                ("GET", "/auth/v4/sessions/forks") => Json(HttpStatusCode.OK, new JsonObject { ["Code"] = 1000, ["Selector"] = Selector, ["UserCode"] = UserCode }),
                ("GET", $"/auth/v4/sessions/forks/{Selector}") when RefuseSelector => Json(HttpStatusCode.BadRequest, new JsonObject { ["Code"] = 2001, ["Error"] = "Invalid selector" }),
                ("GET", $"/auth/v4/sessions/forks/{Selector}") when looks <= PendingLooks => Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["Code"] = 2501, ["Error"] = "Not yet" }),
                ("GET", $"/auth/v4/sessions/forks/{Selector}") => Json(HttpStatusCode.OK, new JsonObject
                {
                    ["Code"] = 1000,
                    ["UID"] = "session-1",
                    ["UserID"] = "user-1",
                    ["AccessToken"] = AccessToken,
                    ["RefreshToken"] = RefreshToken,
                    ["Scopes"] = new JsonArray("drive", "full"),
                    ["Payload"] = _payload,
                }),
                ("GET", "/core/v4/users") => Json(HttpStatusCode.OK, new JsonObject
                {
                    ["Code"] = 1000,
                    ["User"] = new JsonObject
                    {
                        ["ID"] = UserIdAnswered,
                        ["Name"] = "me",
                        ["Email"] = "me@example.com",
                        ["Keys"] = new JsonArray([.. UserKeys.Select(id => (JsonNode)new JsonObject { ["ID"] = id })]),
                    },
                }),
                ("DELETE", "/auth/v4") => End(),
                _ => Json(HttpStatusCode.NotFound, new JsonObject { ["Code"] = 404, ["Error"] = $"No answer for {path}" }),
            };
        }

        private HttpResponseMessage End()
        {
            Ended++;
            return Json(HttpStatusCode.OK, new JsonObject { ["Code"] = 1000 });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body) =>
            new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

        /// <summary>Answers every request itself, so nothing passes on towards the network.</summary>
        private sealed class Answering(ProtonDouble proton) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(proton.Answer(request));
        }
    }
}
