using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Service.Control;
using DriveLinux.Service.Sessions;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The session store and the secrets over it: atomic, encrypted, bound to its key and account, durable before a rotation
/// counts, separate from every disposable cache, and invisible in every response.
/// </summary>
public sealed class SessionTests
{
    private const string AccessToken = "access.token-with/punctuation+and=padding==";
    private const string RefreshToken = "refresh:token;with,punctuation&more!";
    private const string Passphrase = "account-key-passphrase-that-must-never-leak";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void StoreRoundTripsOwnerOnlyAndLeavesNoTemporaryFile()
    {
        using var place = new Place();
        var store = Store(place, out var key);
        store.Write(SessionContent.Fresh() with { AccessToken = AccessToken, RefreshToken = RefreshToken });

        var reopened = new SessionStore(SessionPath(place), key, "account-1", new Redactor()).Open();

        Assert.Equal((AccessToken, RefreshToken), (reopened!.AccessToken, reopened.RefreshToken));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(SessionPath(place)));
        Assert.Equal(["session.store"], Directory.GetFiles(place.State).Select(Path.GetFileName));
        Assert.DoesNotContain(RefreshToken, Encoding.UTF8.GetString(File.ReadAllBytes(SessionPath(place))), StringComparison.Ordinal);
    }

    /// <summary>A disposed store has cleared its copy of the key, so it can neither open nor write the session it held.</summary>
    [Fact]
    public void DisposedStoreHasClearedItsKey()
    {
        using var place = new Place();
        var store = Store(place, out var key);
        store.Write(SessionContent.Fresh() with { AccessToken = AccessToken, RefreshToken = RefreshToken });

        store.Dispose();

        Assert.Throws<SessionStoreLockedException>(() => store.Open());
        Assert.Equal(AccessToken, new SessionStore(SessionPath(place), key, "account-1", new Redactor()).Open()!.AccessToken);
    }

    /// <summary>A copied, moved or altered store is locked, never read as an empty account; only a missing one means sign-in.</summary>
    [Fact]
    public void StoreThatCannotBeOpenedIsLockedNotEmpty()
    {
        using var place = new Place();
        var store = Store(place, out var key);
        Assert.Null(store.Open());
        store.Write(SessionContent.Fresh() with { RefreshToken = RefreshToken });

        Assert.Throws<SessionStoreLockedException>(() => new SessionStore(SessionPath(place), RandomNumberGenerator.GetBytes(32), "account-1", new Redactor()).Open());
        Assert.Throws<SessionStoreLockedException>(() => new SessionStore(SessionPath(place), key, "account-2", new Redactor()).Open());

        var bytes = File.ReadAllBytes(SessionPath(place));
        bytes[^20] ^= 0x01;
        File.WriteAllBytes(SessionPath(place), bytes);
        Assert.Throws<SessionStoreLockedException>(() => new SessionSecrets(store));
    }

    [Fact]
    public void StoreKeyComesOnlyFromTheDeliveredCredential()
    {
        using var place = new Place();
        Assert.Throws<SessionStoreLockedException>(() => SessionStore.LoadKey(null));
        Assert.Throws<SessionStoreLockedException>(() => SessionStore.LoadKey(place.Container));

        File.WriteAllBytes(Path.Combine(place.Container, SessionStore.CredentialName), new byte[16]);
        Assert.Throws<SessionStoreLockedException>(() => SessionStore.LoadKey(place.Container));

        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(Path.Combine(place.Container, SessionStore.CredentialName), key);
        Assert.Equal(key, SessionStore.LoadKey(place.Container));
    }

    /// <summary>A rotated pair is on storage when the rotation returns.</summary>
    [Fact]
    public void RotatedTokensAreOnStorageWhenTheRotationReturns()
    {
        using var place = new Place();
        var store = Store(place, out var key);
        var secrets = new SessionSecrets(store);

        Assert.Equal(SessionDurability.Durable, secrets.Rotate(AccessToken, RefreshToken));

        var fromDisk = new SessionStore(SessionPath(place), key, "account-1", new Redactor()).Open()!;
        Assert.Equal((AccessToken, RefreshToken), (fromDisk.AccessToken, fromDisk.RefreshToken));
    }

    /// <summary>
    /// A rotation the store cannot take keeps the session in memory, says it is at risk rather than
    /// claiming a resumable session, and becomes durable on a successful retry.
    /// </summary>
    [Fact]
    public void FailedRotationWriteIsAtRiskUntilARetrySucceeds()
    {
        using var place = new Place();
        var store = Store(place, out var key);
        var secrets = new SessionSecrets(store);
        secrets.Rotate("first-access-token", "first-refresh-token");
        var failing = true;
        store.WriteFault = () => failing;

        var rotated = secrets.Rotate(AccessToken, RefreshToken);

        Assert.Equal(SessionDurability.AtRisk, rotated);
        Assert.Equal(RefreshToken, secrets.Content.RefreshToken);
        Assert.Equal("first-refresh-token", new SessionStore(SessionPath(place), key, "account-1", new Redactor()).Open()!.RefreshToken);

        failing = false;
        Assert.Equal(SessionDurability.Durable, secrets.Retry());
        Assert.Equal(RefreshToken, new SessionStore(SessionPath(place), key, "account-1", new Redactor()).Open()!.RefreshToken);
    }

    /// <summary>
    /// The Drive cache writes to storage only when a value changes: the SDK writes a node's data back on every read of the
    /// node, and an unchanged value written again leaves the database and its log as they were, while a changed value is
    /// written and read back.
    /// </summary>
    [Fact]
    public async Task DriveCacheWritesOnlyChangedValues()
    {
        using var place = new Place();
        var secrets = new SessionSecrets(Store(place, out _));
        var drivePath = Path.Combine(place.State, "drive-cache.sqlite");
        await using var drive = secrets.DriveCache(drivePath);
        await drive.EnsureValueFormatVersionAsync("drive-v1", Cancel);
        var value = Encoding.UTF8.GetBytes("node operation data");
        await drive.SetAsync("node:1", value, Cancel);
        var written = Stored(drivePath);

        for (var read = 0; read < 200; read++)
        {
            await drive.SetAsync("node:1", value, Cancel);
        }

        Assert.Equal(written, Stored(drivePath));
        await drive.SetAsync("node:1", Encoding.UTF8.GetBytes("changed"), Cancel);
        Assert.NotEqual(written, Stored(drivePath));
        Assert.Equal("changed", Encoding.UTF8.GetString((await drive.TryGetAsync("node:1", Cancel))!));

        // The bytes of the database and of its log, together standing for every write that reached storage.
        static (string, string) Stored(string path) =>
            (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), File.Exists(path + "-wal") ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path + "-wal"))) : string.Empty);
    }

    /// <summary>
    /// The account's key material lives in the session store, survives the disposable Drive cache
    /// being lost or corrupted, and refuses a format change or a clear that would erase it.
    /// </summary>
    [Fact]
    public async Task KeyMaterialSurvivesTheDisposableCache()
    {
        using var place = new Place();
        var store = Store(place, out var key);
        var secrets = new SessionSecrets(store);
        var account = secrets.AccountCache();
        await account.EnsureValueFormatVersionAsync("account-v1", Cancel);
        await account.SetAsync("passphrase:primary", Encoding.UTF8.GetBytes(Passphrase), Cancel);
        await account.SetAsync("empty", Array.Empty<byte>(), Cancel);

        var drivePath = Path.Combine(place.State, "drive-cache.sqlite");
        await using (var drive = secrets.DriveCache(drivePath))
        {
            await drive.EnsureValueFormatVersionAsync("drive-v1", Cancel);
            await drive.SetAsync("share-key", Encoding.UTF8.GetBytes("decrypted share key"), Cancel);
        }

        File.Delete(drivePath);
        await using (var rebuilt = new SessionSecrets(Store(place, key)).DriveCache(drivePath))
        {
            await rebuilt.EnsureValueFormatVersionAsync("drive-v1", Cancel);
            Assert.Null(await rebuilt.TryGetAsync("share-key", Cancel));
        }

        var reopened = new SessionSecrets(Store(place, key)).AccountCache();
        Assert.Equal(Passphrase, Encoding.UTF8.GetString((await reopened.TryGetAsync("passphrase:primary", Cancel))!));
        Assert.Null(await reopened.TryGetAsync("empty", Cancel));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await reopened.EnsureValueFormatVersionAsync("someone-else-v2", Cancel));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await reopened.ClearAsync());
        Assert.Equal(Passphrase, Encoding.UTF8.GetString((await reopened.TryGetAsync("passphrase:primary", Cancel))!));
    }

    /// <summary>
    /// Tokens with punctuation, a key passphrase, an armoured private key and an authentication
    /// request body never leave in a response, including through an exception from a failed key import.
    /// </summary>
    [Fact]
    public async Task NoSessionSecretLeavesInAnyResponse()
    {
        using var place = new Place();
        var redactor = new Redactor();
        Directory.CreateDirectory(place.State);
        var store = new SessionStore(SessionPath(place), RandomNumberGenerator.GetBytes(32), "account-1", redactor);
        var secrets = new SessionSecrets(store);
        secrets.Rotate(AccessToken, RefreshToken);
        await secrets.AccountCache().SetAsync("passphrase:primary", Encoding.UTF8.GetBytes(Passphrase), Cancel);
        await using var server = new ControlServer(place.Socket("leak"), new LeakingHandler(), redactor, Owner());
        server.Start();

        foreach (var operation in new[] { "body", "import" })
        {
            var response = await CommandClient.SendAsync(place.Socket("leak"), new ControlRequest(Protocol.Version, operation, operation, Caller: "test"), TimeSpan.FromSeconds(10), Cancel);
            var text = JsonSerializer.Serialize(response, Protocol.Json);
            foreach (var secret in new[] { AccessToken, RefreshToken, Passphrase, "PRIVATE KEY BLOCK", Convert.ToBase64String(secrets.Content.DriveCacheKey) })
            {
                Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
            }
        }
    }

    private static string SessionPath(Place place) => Path.Combine(place.State, "session.store");

    private static SessionStore Store(Place place, out byte[] key)
    {
        key = RandomNumberGenerator.GetBytes(32);
        return Store(place, key);
    }

    private static SessionStore Store(Place place, byte[] key)
    {
        Directory.CreateDirectory(place.State);
        return new SessionStore(SessionPath(place), key, "account-1", new Redactor());
    }

    private static uint Owner() =>
        uint.Parse(File.ReadLines("/proc/self/status").First(line => line.StartsWith("Uid:", StringComparison.Ordinal)).Split('\t', StringSplitOptions.RemoveEmptyEntries)[2], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Answers with the shapes a debug path would produce: a logged request body, and a failed key import.</summary>
    private sealed class LeakingHandler : IControlHandler
    {
        public Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken)
        {
            if (request.Operation == "import")
            {
                throw new CryptographicException($"Key import failed for passphrase {Passphrase} with key -----BEGIN PGP PRIVATE KEY BLOCK-----\nabc\n-----END PGP PRIVATE KEY BLOCK-----");
            }

            return Task.FromResult(new ControlResponse(Protocol.Version, request.RequestId, ResultClass.Completed, new JsonObject
            {
                ["request_body"] = $"{{\"RefreshToken\":\"{RefreshToken}\",\"AccessToken\":\"{AccessToken}\"}}",
                ["header"] = $"Authorization: Bearer {AccessToken}",
                ["note"] = $"refreshed with {RefreshToken}",
            }));
        }
    }
}
