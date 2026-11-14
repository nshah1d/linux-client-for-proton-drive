using Proton.Sdk.Caching;

namespace DriveLinux.Service.Sessions;

/// <summary>
/// Passes a cache's writes through only when they change what it holds. The Drive SDK writes a node's operation data back
/// every time it reads the node, and the encrypted store seals every write afresh, so without this an unchanged value
/// rewrites its row and the database's log on every read, and a service that reads the same few folders every pass
/// writes to storage continuously while it has nothing to do.
/// </summary>
/// <remarks>
/// The comparison is made against what the store returns for the key, decrypted, so nothing is held in memory and a value
/// the store lost or cleared is written again. Reading costs less than writing: a page already cached and one
/// decryption, against a sealed write, its page and the log's.
/// </remarks>
internal sealed class UnchangedWritesSkipped(ICacheRepository inner) : ICacheRepository
{
    public ValueTask EnsureValueFormatVersionAsync(string valueFormatVersion, CancellationToken cancellationToken) =>
        inner.EnsureValueFormatVersionAsync(valueFormatVersion, cancellationToken);

    public async ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken)
    {
        if (await inner.TryGetAsync(key, cancellationToken).ConfigureAwait(false) is { } held && held.AsSpan().SequenceEqual(value.Span))
        {
            return;
        }

        await inner.SetAsync(key, value, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken) => inner.RemoveAsync(key, cancellationToken);

    public ValueTask ClearAsync() => inner.ClearAsync();

    public ValueTask<byte[]?> TryGetAsync(string key, CancellationToken cancellationToken) => inner.TryGetAsync(key, cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
