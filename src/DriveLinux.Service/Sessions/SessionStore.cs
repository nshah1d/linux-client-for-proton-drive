using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DriveLinux.Local;
using DriveLinux.Service.Control;

namespace DriveLinux.Service.Sessions;

/// <summary>Everything durable about one account's session: identity, tokens, key material for the SDK, and the Drive cache key.</summary>
/// <param name="SessionId">Proton's identity for the session.</param>
/// <param name="AccessToken">The access token in use, replaced each time it is refreshed.</param>
/// <param name="RefreshToken">The token that refreshes the access token, replaced with it.</param>
/// <param name="ClientId">The identifier the client gives itself to Drive, made at the first sign-in and kept across later ones.</param>
/// <param name="AccountCache">The account module's cache entries, kept here rather than in any evictable cache.</param>
/// <param name="AccountCacheFormat">The format the account module wrote its cache entries in; changing it is refused, since the entries hold the account's key passphrases.</param>
/// <param name="DriveCacheKey">The 256-bit key of the disposable, encrypted Drive cache.</param>
/// <param name="Username">The account name the session was signed in with, which resuming the session needs.</param>
/// <param name="UserId">The account's user identity as Proton reports it.</param>
/// <param name="Scopes">The scopes the session was granted.</param>
public sealed record SessionContent(
    string? SessionId,
    string? AccessToken,
    string? RefreshToken,
    string? ClientId,
    IReadOnlyDictionary<string, byte[]> AccountCache,
    string? AccountCacheFormat,
    byte[] DriveCacheKey,
    string? Username = null,
    string? UserId = null,
    IReadOnlyList<string>? Scopes = null)
{
    public static SessionContent Fresh() => new(null, null, null, null, new Dictionary<string, byte[]>(StringComparer.Ordinal), null, RandomNumberGenerator.GetBytes(32));
}

/// <summary>The session store exists but cannot be opened with this key, so authentication is blocked, not absent.</summary>
public sealed class SessionStoreLockedException : Exception
{
    public SessionStoreLockedException()
    {
    }

    public SessionStoreLockedException(string message)
        : base(message)
    {
    }

    public SessionStoreLockedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// One account's session secrets in one file, encrypted with AES-256-GCM under a 256-bit store key the service is given
/// and never writes, and replaced atomically on every change.
/// </summary>
/// <remarks>
/// <para>
/// The file is a four-byte magic, a format version, a 96-bit nonce drawn afresh for every write, the ciphertext and a
/// 128-bit tag; the magic, version and account identity are bound in as associated data, so a file moved to another
/// account or altered in any byte does not open. A file that does not open is a locked store, reported as such, never
/// read as an empty account. A missing file is no session, which means sign-in is required.
/// </para>
/// <para>
/// Every secret the store holds is registered with the redactor when it is read or written, so no response or log can
/// carry it.
/// </para>
/// </remarks>
public sealed class SessionStore : IDisposable
{
    /// <summary>The name of the systemd credential that carries the store key.</summary>
    public const string CredentialName = "drive-linux-store-key";

    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const byte FormatVersion = 1;
    private static readonly byte[] Magic = "PDLS"u8.ToArray();

    private readonly string _path;
    private readonly byte[] _key;
    private readonly string _accountId;
    private readonly Redactor _redactor;

    public SessionStore(string path, ReadOnlySpan<byte> key, string accountId, Redactor redactor)
    {
        if (key.Length != KeyBytes)
        {
            throw new ArgumentException($"The key for saved sign-in details must be {KeyBytes} bytes.", nameof(key));
        }

        _path = path;
        _key = key.ToArray();
        _accountId = accountId;
        _redactor = redactor;
    }

    /// <summary>Makes every write fail as a full or failing disk would, while the test returns true.</summary>
    internal Func<bool>? WriteFault { get; set; }

    /// <summary>Reads the store key systemd delivered to the service, which never touches the disk in clear.</summary>
    /// <exception cref="SessionStoreLockedException">No key was delivered, or it is not a store key.</exception>
    public static byte[] LoadKey(string? credentialsDirectory)
    {
        var path = credentialsDirectory is null ? null : Path.Combine(credentialsDirectory, CredentialName);
        if (path is null || !File.Exists(path))
        {
            throw new SessionStoreLockedException("The service didn't receive its encryption key. Saved sign-in details stay locked");
        }

        var key = File.ReadAllBytes(path);
        return key.Length == KeyBytes ? key : throw new SessionStoreLockedException("The encryption key for saved sign-in details must be 256 bits");
    }

    /// <summary>Opens the store: its content, or null when there is no session yet.</summary>
    /// <exception cref="SessionStoreLockedException">The file exists and cannot be opened with this key.</exception>
    public SessionContent? Open()
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        var sealedBytes = File.ReadAllBytes(_path);
        var header = Magic.Length + 1;
        if (sealedBytes.Length < header + NonceBytes + TagBytes || !sealedBytes.AsSpan(0, Magic.Length).SequenceEqual(Magic) || sealedBytes[Magic.Length] != FormatVersion)
        {
            throw new SessionStoreLockedException("This app version can't read the saved sign-in format");
        }

        var nonce = sealedBytes.AsSpan(header, NonceBytes);
        var cipher = sealedBytes.AsSpan(header + NonceBytes, sealedBytes.Length - header - NonceBytes - TagBytes);
        var tag = sealedBytes.AsSpan(sealedBytes.Length - TagBytes);
        var plain = new byte[cipher.Length];
        try
        {
            try
            {
                using var aes = new AesGcm(_key, TagBytes);
                aes.Decrypt(nonce, cipher, tag, plain, AssociatedData());
            }
            catch (AuthenticationTagMismatchException exception)
            {
                throw new SessionStoreLockedException("Couldn't unlock the saved sign-in details. The key may be wrong, or the saved details may have changed", exception);
            }

            var content = JsonSerializer.Deserialize<SessionContent>(plain) ?? throw new SessionStoreLockedException("The saved sign-in details are empty");
            Register(content);
            return content;
        }
        finally
        {
            // The decrypted bytes are cleared on every path; what the content holds lives on only as its own fields.
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Clears the store key, after which the store can be neither opened nor written.</summary>
    public void Dispose() => CryptographicOperations.ZeroMemory(_key);

    /// <summary>Encrypts and replaces the store atomically; when this returns, the content is on storage.</summary>
    public void Write(SessionContent content)
    {
        Register(content);
        if (WriteFault?.Invoke() == true)
        {
            throw new IOException("Couldn't save the sign-in details");
        }

        var plain = JsonSerializer.SerializeToUtf8Bytes(content);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagBytes];
        try
        {
            using var aes = new AesGcm(_key, TagBytes);
            aes.Encrypt(nonce, plain, cipher, tag, AssociatedData());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
        var sealedBytes = new byte[Magic.Length + 1 + NonceBytes + cipher.Length + TagBytes];
        Magic.CopyTo(sealedBytes, 0);
        sealedBytes[Magic.Length] = FormatVersion;
        nonce.CopyTo(sealedBytes, Magic.Length + 1);
        cipher.CopyTo(sealedBytes, Magic.Length + 1 + NonceBytes);
        tag.CopyTo(sealedBytes, sealedBytes.Length - TagBytes);
        DurableFile.Replace(_path, sealedBytes, mode: 0x180);
    }

    private byte[] AssociatedData() => [.. Magic, FormatVersion, .. Encoding.UTF8.GetBytes(_accountId)];

    private void Register(SessionContent content)
    {
        foreach (var secret in new[] { content.AccessToken, content.RefreshToken, content.SessionId })
        {
            if (secret is { Length: >= 8 })
            {
                _redactor.Register(secret);
            }
        }

        _redactor.Register(Convert.ToBase64String(content.DriveCacheKey));
        foreach (var value in content.AccountCache.Values.Where(value => value.Length >= 8))
        {
            _redactor.Register(Convert.ToBase64String(value));
            if (TryText(value) is { Length: >= 8 } text)
            {
                _redactor.Register(text);
            }
        }
    }

    private static string? TryText(byte[] value)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(value);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
