using DriveLinux.Sync;
using Microsoft.Data.Sqlite;
using Proton.Sdk.Caching;

namespace DriveLinux.Service.Sessions;

/// <summary>
/// The Drive cache's file: entries by key in SQLite, in the same schema as the SDK's own cache file, so either opens a
/// file the other wrote. A read never writes. A write replaces its entry, and once the cache holds
/// <see cref="MaxEntries"/> a new key first evicts the quarter written longest ago.
/// </summary>
/// <remarks>
/// The SDK's cache file records every read as a write, to order its evictions by last use, and the Drive SDK reads and
/// writes a node's data on every read of the node, so a service that reads the same few folders every pass would write
/// to storage continuously while it had nothing to do. Ordering evictions by last write instead costs a node read often
/// but written once an extra fetch when it is evicted, which the cache, being disposable, already allows for.
/// </remarks>
internal sealed class DriveCacheStore : ICacheRepository, IDisposable
{
    /// <summary>The most entries held, as the SDK's cache file holds by default.</summary>
    public const int MaxEntries = 1000;

    private const int DatabaseSchemaVersion = 1;

    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();

    private DriveCacheStore(SqliteConnection connection)
    {
        _connection = connection;
    }

    /// <summary>Opens the file, creating it or replacing a schema of another version.</summary>
    public static DriveCacheStore OpenFile(string path)
    {
        var connection = new SqliteConnection(SqliteConnections.For(path));
        try
        {
            connection.Open();
            Execute(connection, "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;");
            if (StoredSchemaVersion(connection) != DatabaseSchemaVersion)
            {
                Execute(connection, """
                    DROP TABLE IF EXISTS Entries;
                    DROP INDEX IF EXISTS idx_entries_last_accessed;
                    DROP INDEX IF EXISTS idx_cacheversion_database_schema_version;
                    DROP TABLE IF EXISTS CacheVersion;
                    """);
                EnsureSchema(connection);
                WriteVersion(connection, valueFormatVersion: null);
            }
            else
            {
                EnsureSchema(connection);
            }

            return new DriveCacheStore(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Wipes every entry when the stored value format differs from this one, then records this one.</summary>
    public ValueTask EnsureValueFormatVersionAsync(string valueFormatVersion, CancellationToken cancellationToken) => Run(() =>
    {
        using var read = _connection.CreateCommand();
        read.CommandText = "SELECT ValueFormatVersion FROM CacheVersion LIMIT 1";
        if (string.Equals(read.ExecuteScalar() as string, valueFormatVersion, StringComparison.Ordinal))
        {
            return;
        }

        using var transaction = _connection.BeginTransaction();
        Execute(_connection, "DELETE FROM Entries", transaction);
        WriteVersion(_connection, valueFormatVersion, transaction);
        transaction.Commit();
    });

    public ValueTask SetAsync(string key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken) => Run(() => Set(key, value));

    /// <summary>Writes an entry, first evicting the quarter written longest ago when a new key would pass the limit.</summary>
    public void Set(string key, ReadOnlyMemory<byte> value)
    {
        lock (_gate)
        {
            SetHeld(key, value);
        }
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken) => Run(() =>
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "DELETE FROM Entries WHERE Key = $key";
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    });

    public ValueTask ClearAsync() => Run(() => Execute(_connection, "DELETE FROM Entries"));

    public ValueTask<byte[]?> TryGetAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            return ValueTask.FromResult(TryGet(key));
        }
        catch (Exception exception)
        {
            return ValueTask.FromException<byte[]?>(exception);
        }
    }

    /// <summary>The entry's value, or null; reading it writes nothing.</summary>
    public byte[]? TryGet(string key)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT Value FROM Entries WHERE Key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as byte[];
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _connection.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void SetHeld(string key, ReadOnlyMemory<byte> value)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT (SELECT COUNT(*) FROM Entries), EXISTS (SELECT 1 FROM Entries WHERE Key = $key)";
        command.Parameters.AddWithValue("$key", key);
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            if (reader.GetInt32(0) >= MaxEntries && reader.GetInt64(1) == 0)
            {
                reader.Close();
                using var evict = _connection.CreateCommand();
                evict.Transaction = transaction;
                evict.CommandText = "DELETE FROM Entries WHERE Key IN (SELECT Key FROM Entries ORDER BY LastAccessedUtc ASC LIMIT $count)";
                evict.Parameters.AddWithValue("$count", Math.Max(1, MaxEntries / 4));
                evict.ExecuteNonQuery();
            }
        }

        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO Entries (Key, Value, LastAccessedUtc) VALUES ($key, $value, $written)
            ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value, LastAccessedUtc = excluded.LastAccessedUtc
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value.ToArray());
        command.Parameters.AddWithValue("$written", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static int? StoredSchemaVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'CacheVersion'";
        if (command.ExecuteScalar() is null)
        {
            return null;
        }

        command.CommandText = "SELECT DatabaseSchemaVersion FROM CacheVersion LIMIT 1";
        return command.ExecuteScalar() is long version ? (int)version : null;
    }

    private static void EnsureSchema(SqliteConnection connection) => Execute(connection, """
        CREATE TABLE IF NOT EXISTS Entries (
            Key TEXT NOT NULL,
            Value BLOB NOT NULL,
            LastAccessedUtc INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (Key));
        CREATE INDEX IF NOT EXISTS idx_entries_last_accessed ON Entries(LastAccessedUtc);
        CREATE TABLE IF NOT EXISTS CacheVersion (
            DatabaseSchemaVersion INTEGER NOT NULL,
            ValueFormatVersion TEXT);
        CREATE UNIQUE INDEX IF NOT EXISTS idx_cacheversion_database_schema_version ON CacheVersion(DatabaseSchemaVersion);
        """);

    private static void WriteVersion(SqliteConnection connection, string? valueFormatVersion, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO CacheVersion (DatabaseSchemaVersion, ValueFormatVersion) VALUES ($schema, $format)
            ON CONFLICT (DatabaseSchemaVersion) DO UPDATE SET ValueFormatVersion = excluded.ValueFormatVersion
            """;
        command.Parameters.AddWithValue("$schema", DatabaseSchemaVersion);
        command.Parameters.AddWithValue("$format", (object?)valueFormatVersion ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private ValueTask Run(Action action)
    {
        try
        {
            lock (_gate)
            {
                action();
            }

            return ValueTask.CompletedTask;
        }
        catch (Exception exception)
        {
            return ValueTask.FromException(exception);
        }
    }
}
