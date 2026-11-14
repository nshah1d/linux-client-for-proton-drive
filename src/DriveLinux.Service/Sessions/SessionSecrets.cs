using Proton.Sdk.Caching;

namespace DriveLinux.Service.Sessions;

/// <summary>Whether the session held in memory is also on storage.</summary>
public enum SessionDurability
{
    /// <summary>What the service holds is what the store holds; a restart resumes it.</summary>
    Durable,

    /// <summary>
    /// The service holds a change the store could not take. The session works until the service stops, and a restart
    /// before a successful write would need a new sign-in.
    /// </summary>
    AtRisk,
}

/// <summary>
/// The service's live session secrets over its store. Every change is written to the store before it counts as made:
/// a rotated token pair is durable before the rotation is reported complete, and a write that fails keeps the change in
/// memory, reports the session at risk and is retried, so success is never claimed for a session a restart would lose.
/// </summary>
public sealed class SessionSecrets
{
    private readonly SessionStore _store;
    private readonly object _gate = new();
    private SessionContent _content;

    /// <exception cref="SessionStoreLockedException">The store exists and cannot be opened.</exception>
    public SessionSecrets(SessionStore store)
    {
        _store = store;
        _content = store.Open() ?? SessionContent.Fresh();
        Durability = SessionDurability.Durable;
    }

    public SessionDurability Durability { get; private set; }

    /// <summary>Whether a session is held at all; without one, sign-in is required.</summary>
    public bool HasSession
    {
        get
        {
            lock (_gate)
            {
                return _content.RefreshToken is not null;
            }
        }
    }

    public SessionContent Content
    {
        get
        {
            lock (_gate)
            {
                return _content;
            }
        }
    }

    /// <summary>Takes a rotated token pair; returns once it is on storage, or reports the session at risk if it is not.</summary>
    public SessionDurability Rotate(string accessToken, string refreshToken) => Change(content => content with { AccessToken = accessToken, RefreshToken = refreshToken });

    /// <summary>
    /// Replaces the whole session in one write, as a completed sign-in does, so the store never holds part of a session.
    /// </summary>
    public SessionDurability Replace(SessionContent content) => Change(_ => content);

    /// <summary>Writes again a change the store could not take before.</summary>
    public SessionDurability Retry() => Change(content => content);

    internal SessionDurability Change(Func<SessionContent, SessionContent> change)
    {
        lock (_gate)
        {
            _content = change(_content);
            try
            {
                _store.Write(_content);
                Durability = SessionDurability.Durable;
            }
            catch (IOException)
            {
                Durability = SessionDurability.AtRisk;
            }

            return Durability;
        }
    }

    /// <summary>The account module's cache, held in the session store and evicting nothing.</summary>
    public ICacheRepository AccountCache() => new SessionCacheRepository(this);

    /// <summary>
    /// The Drive client's cache: a SQLite file under the SDK's own encryption with the key the store holds, written only
    /// when a value changes. It may be cleared or lost at any time and is rebuilt from the service.
    /// </summary>
    public ICacheRepository DriveCache(string path) => new UnchangedWritesSkipped(new EncryptedCacheRepository(DriveCacheStore.OpenFile(path), Content.DriveCacheKey));
}

/// <summary>
/// The account module's cache repository, backed by the session store: nothing is evicted, a value is durable before a
/// write returns, an empty value reads as absent, and a request to change the format refuses rather than wipes, because
/// the account's key passphrases live here and nowhere else.
/// </summary>
internal sealed class SessionCacheRepository(SessionSecrets secrets) : ICacheRepository
{
    public ValueTask EnsureValueFormatVersionAsync(string valueFormatVersion, CancellationToken cancellationToken)
    {
        var current = secrets.Content.AccountCacheFormat;
        if (current is null)
        {
            Write(content => content with { AccountCacheFormat = valueFormatVersion });
        }
        else if (current != valueFormatVersion)
        {
            throw new InvalidOperationException($"Saved account details use format {current}. Changing to {valueFormatVersion} would erase encryption keys, so the change was refused");
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken)
    {
        Write(content => content with { AccountCache = new Dictionary<string, byte[]>(content.AccountCache, StringComparer.Ordinal) { [key] = value.ToArray() } });
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken)
    {
        Write(content =>
        {
            var entries = new Dictionary<string, byte[]>(content.AccountCache, StringComparer.Ordinal);
            entries.Remove(key);
            return content with { AccountCache = entries };
        });
        return ValueTask.CompletedTask;
    }

    /// <summary>Refused: clearing would erase the account's key material, which only an explicit sign-out may do.</summary>
    public ValueTask ClearAsync() =>
        ValueTask.FromException(new InvalidOperationException("Saved account details contain encryption keys and can't be cleared as a cache"));

    public ValueTask<byte[]?> TryGetAsync(string key, CancellationToken cancellationToken) =>
        ValueTask.FromResult(secrets.Content.AccountCache.TryGetValue(key, out var value) && value.Length > 0 ? value : null);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void Write(Func<SessionContent, SessionContent> change)
    {
        if (secrets.Change(change) == SessionDurability.AtRisk)
        {
            throw new IOException("Couldn't save the updated account details. They are held in memory only");
        }
    }
}
