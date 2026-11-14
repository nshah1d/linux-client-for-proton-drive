using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>The conflicts each root holds until an explicit decision closes them.</summary>
/// <remarks>Kept in the operation journal's database, on its connection and under its lock.</remarks>
public sealed class ConflictRecords
{
    /// <summary>A root's undecided conflicts, read for its status and its recovery actions.</summary>
    internal const string OpenSql = "SELECT id, root_id, kind, original_path, recovery_path, remote_node_id, recorded_at, local_identity, local_sha1, remote_sha1, actions FROM conflicts WHERE decided = 0 AND root_id = $root ORDER BY id";

    private readonly OperationJournal _journal;

    internal ConflictRecords(OperationJournal journal)
    {
        _journal = journal;
    }

    public long Record(int rootId, ConflictFacts facts, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            return Insert(rootId, facts, at, transaction: null);
        }
    }

    /// <summary>
    /// Records a conflict unless the root already holds one of the same kind at the same kept path, decided or not, so a
    /// copy whose name is unique to it is recorded once however often it is written again; the record's id, or null when
    /// it was already held.
    /// </summary>
    public long? RecordOnce(int rootId, ConflictFacts facts, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            using var held = _journal.Connection.CreateCommand();
            held.CommandText = "SELECT 1 FROM conflicts WHERE root_id = $root AND kind = $kind AND recovery_path = $kept LIMIT 1";
            held.Parameters.AddWithValue("$root", rootId);
            held.Parameters.AddWithValue("$kind", facts.Kind);
            held.Parameters.AddWithValue("$kept", facts.KeptPath);
            return held.ExecuteScalar() is null ? Insert(rootId, facts, at, transaction: null) : null;
        }
    }

    /// <summary>Records the explicit decision that closes a conflict.</summary>
    public void Decide(long conflictId, string decision)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "UPDATE conflicts SET decided = 1, decision = $decision WHERE id = $id";
            command.Parameters.AddWithValue("$decision", decision);
            command.Parameters.AddWithValue("$id", conflictId);
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<ConflictRecord> Open(int rootId)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = OpenSql;
            command.Parameters.AddWithValue("$root", rootId);
            using var reader = command.ExecuteReader();
            var conflicts = new List<ConflictRecord>();
            while (reader.Read())
            {
                conflicts.Add(new ConflictRecord(
                    reader.GetInt64(0),
                    reader.GetInt32(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture),
                    reader.IsDBNull(7) ? null : reader.GetInt64(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    System.Text.Json.JsonSerializer.Deserialize<string[]>(reader.GetString(10)) ?? []));
            }

            return conflicts;
        }
    }

    internal long Insert(int rootId, ConflictFacts facts, DateTimeOffset at, SqliteTransaction? transaction)
    {
        using var insert = _journal.Connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO conflicts (root_id, kind, original_path, recovery_path, remote_node_id, recorded_at, local_identity, local_sha1, remote_sha1, actions)
            VALUES ($root, $kind, $original, $kept, $remote, $at, $localIdentity, $localSha1, $remoteSha1, $actions) RETURNING id
            """;
        insert.Parameters.AddWithValue("$root", rootId);
        insert.Parameters.AddWithValue("$kind", facts.Kind);
        insert.Parameters.AddWithValue("$original", facts.OriginalPath);
        insert.Parameters.AddWithValue("$kept", facts.KeptPath);
        insert.Parameters.AddWithValue("$remote", facts.RemoteNodeId);
        insert.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
        insert.Parameters.AddWithValue("$localIdentity", (object?)facts.LocalIdentity ?? DBNull.Value);
        insert.Parameters.AddWithValue("$localSha1", (object?)facts.LocalSha1 ?? DBNull.Value);
        insert.Parameters.AddWithValue("$remoteSha1", (object?)facts.RemoteSha1 ?? DBNull.Value);
        insert.Parameters.AddWithValue("$actions", System.Text.Json.JsonSerializer.Serialize(facts.Actions));
        return Convert.ToInt64(insert.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
