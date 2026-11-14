using System.Collections.Concurrent;
using DriveLinux.Local;
using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>
/// Content baselines in a SQLite file in a root's state directory. Changes collect in memory and are written in one
/// transaction by <see cref="Flush"/>, which the driver calls after every pass, and whenever enough have collected.
/// </summary>
/// <remarks>
/// A change lost to a crash before its flush makes a file look changed at the next start, never unchanged: a lost stamp
/// or digest differs from what the engine recorded or is absent, and a lost status change time sends the file to be
/// read again. Reads go to the file for anything not waiting in memory, so the whole set is never held at once.
/// </remarks>
public sealed class SqliteContentBaselines : IContentBaselines, IDisposable
{
    /// <summary>The store's schema version, recorded in it and refused when a store holds a newer one.</summary>
    public const int SchemaVersion = 1;

    private const int FlushThreshold = 10_000;

    private readonly SqliteConnection _connection;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<long, ContentBaseline?> _waiting = new();

    /// <exception cref="StoreFromNewerBuildException">The store was written by a newer build; it is left as it is.</exception>
    public SqliteContentBaselines(string databasePath)
    {
        StoreSchema.RefuseNewer(databasePath, SchemaVersion);
        _connection = new SqliteConnection(SqliteConnections.For(databasePath));
        _connection.Open();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS baselines (
                identity INTEGER PRIMARY KEY,
                size INTEGER NOT NULL,
                modified INTEGER NOT NULL,
                changed INTEGER NOT NULL,
                sha1 BLOB,
                stamp INTEGER NOT NULL);
            """;
        command.ExecuteNonQuery();
        StoreSchema.Stamp(_connection, SchemaVersion);
    }

    public ContentBaseline? Find(long identity)
    {
        if (_waiting.TryGetValue(identity, out var waiting))
        {
            return waiting;
        }

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT size, modified, changed, sha1, stamp FROM baselines WHERE identity = $identity";
            command.Parameters.AddWithValue("$identity", identity);
            using var reader = command.ExecuteReader();
            return reader.Read()
                ? new ContentBaseline(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : (byte[])reader[3], reader.GetInt64(4))
                : null;
        }
    }

    public void Put(long identity, ContentBaseline baseline) => Wait(identity, baseline);

    public void Forget(long identity) => Wait(identity, null);

    /// <summary>Writes every waiting change in one transaction.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_waiting.IsEmpty)
            {
                return;
            }

            using var transaction = _connection.BeginTransaction();
            using var upsert = _connection.CreateCommand();
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO baselines (identity, size, modified, changed, sha1, stamp) VALUES ($identity, $size, $modified, $changed, $sha1, $stamp)
                ON CONFLICT (identity) DO UPDATE SET size = excluded.size, modified = excluded.modified, changed = excluded.changed, sha1 = excluded.sha1, stamp = excluded.stamp
                """;
            using var delete = _connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM baselines WHERE identity = $identity";

            var written = new List<KeyValuePair<long, ContentBaseline?>>();
            foreach (var change in _waiting)
            {
                if (change.Value is { } baseline)
                {
                    upsert.Parameters.Clear();
                    upsert.Parameters.AddWithValue("$identity", change.Key);
                    upsert.Parameters.AddWithValue("$size", baseline.Size);
                    upsert.Parameters.AddWithValue("$modified", baseline.ModifiedNanoseconds);
                    upsert.Parameters.AddWithValue("$changed", baseline.ChangedNanoseconds);
                    upsert.Parameters.AddWithValue("$sha1", (object?)baseline.Sha1 ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("$stamp", baseline.Stamp);
                    upsert.ExecuteNonQuery();
                }
                else
                {
                    delete.Parameters.Clear();
                    delete.Parameters.AddWithValue("$identity", change.Key);
                    delete.ExecuteNonQuery();
                }

                written.Add(change);
            }

            transaction.Commit();

            // A change made while the transaction ran is newer than the one written, and stays waiting.
            foreach (var change in written)
            {
                _waiting.TryRemove(change);
            }
        }
    }

    public void Dispose()
    {
        Flush();
        _connection.Dispose();
    }

    private void Wait(long identity, ContentBaseline? baseline)
    {
        _waiting[identity] = baseline;
        if (_waiting.Count >= FlushThreshold)
        {
            Flush();
        }
    }
}
