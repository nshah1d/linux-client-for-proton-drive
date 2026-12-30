using System.Globalization;
using DriveLinux.Local;

namespace DriveLinux.Sync;

/// <summary>
/// The receipts of downloads committed into each root and the temporary files downloads began, so a crash at any point
/// leaves the next start something it can settle.
/// </summary>
/// <remarks>Kept in the operation journal's database, on its connection and under its lock.</remarks>
public sealed class LocalCommitRecords
{
    /// <summary>A root's download commits the engine is not yet known to hold, read after every pass that settles.</summary>
    internal const string UnsettledSql = """
        SELECT id, kind, parent_path, name, new_identity, previous_identity, previous_name, content_sha1, previous_size, previous_modified, previous_changed, previous_sha1, parent_identity
        FROM local_commits WHERE settled = 0 AND root_id = $root ORDER BY id
        """;

    /// <summary>A batch of the settled download commits recorded at or before a row.</summary>
    internal const string SettledThroughSql = "DELETE FROM local_commits WHERE id IN (SELECT id FROM local_commits WHERE settled = 1 AND id <= $cut LIMIT $batch)";

    private readonly OperationJournal _journal;

    internal LocalCommitRecords(OperationJournal journal)
    {
        _journal = journal;
    }

    /// <summary>
    /// Deletes up to a batch of the settled download commits recorded at or before a row, and returns how many. A
    /// settled receipt's download is held by the engine, so nothing reads it again; unsettled receipts are never deleted.
    /// </summary>
    internal int DeleteSettledThrough(long cut, int batch)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = SettledThroughSql;
            command.Parameters.AddWithValue("$cut", cut);
            command.Parameters.AddWithValue("$batch", batch);
            return command.ExecuteNonQuery();
        }
    }

    /// <summary>Records a download's commit before it happens, and returns its receipt number.</summary>
    public long Record(int rootId, LocalCommit commit, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = """
                INSERT INTO local_commits (root_id, kind, parent_path, name, new_identity, previous_identity, previous_name, content_sha1, recorded_at, previous_size, previous_modified, previous_sha1, parent_identity)
                VALUES ($root, $kind, $parent, $name, $new, $previous, $previousName, $sha1, $at, $previousSize, $previousModified, $previousSha1, $parentIdentity) RETURNING id
                """;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$kind", commit.Kind.ToString());
            command.Parameters.AddWithValue("$parent", commit.ParentPath);
            command.Parameters.AddWithValue("$name", commit.Name);
            command.Parameters.AddWithValue("$new", commit.NewIdentity);
            command.Parameters.AddWithValue("$previous", (object?)commit.PreviousIdentity ?? DBNull.Value);
            command.Parameters.AddWithValue("$previousName", (object?)commit.PreviousName ?? DBNull.Value);
            command.Parameters.AddWithValue("$sha1", commit.Sha1);
            command.Parameters.AddWithValue("$previousSize", (object?)commit.PreviousSize ?? DBNull.Value);
            command.Parameters.AddWithValue("$previousModified", (object?)commit.PreviousModified ?? DBNull.Value);
            command.Parameters.AddWithValue("$previousSha1", (object?)commit.PreviousSha1 ?? DBNull.Value);
            command.Parameters.AddWithValue("$parentIdentity", (object?)commit.ParentIdentity ?? DBNull.Value);
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    public void MovePrevious(long receipt, string previousName) =>
        _journal.Update("UPDATE local_commits SET previous_name = $value WHERE id = $id", receipt, previousName);

    /// <summary>Records the status change time a replaced file has once it stands under its kept name.</summary>
    public void RecordPreviousChanged(long receipt, long changed)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "UPDATE local_commits SET previous_changed = $changed WHERE id = $id";
            command.Parameters.AddWithValue("$changed", changed);
            command.Parameters.AddWithValue("$id", receipt);
            command.ExecuteNonQuery();
        }
    }

    public void Settle(long receipt) => _journal.Update("UPDATE local_commits SET settled = 1 WHERE id = $id", receipt, null);

    /// <summary>
    /// Settles a receipt and records the conflict its commit left, in one transaction: after a crash either both happened
    /// or neither did, so a receipt resolved again at start never records its conflict a second time.
    /// </summary>
    public long SettleWithConflict(long receipt, int rootId, ConflictFacts facts, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var transaction = _journal.Connection.BeginTransaction();
            var conflictId = _journal.Conflicts.Insert(rootId, facts, at, transaction);

            using (var settle = _journal.Connection.CreateCommand())
            {
                settle.Transaction = transaction;
                settle.CommandText = "UPDATE local_commits SET settled = 1 WHERE id = $id";
                settle.Parameters.AddWithValue("$id", receipt);
                settle.ExecuteNonQuery();
            }

            transaction.Commit();
            return conflictId;
        }
    }

    /// <summary>Download commits not yet known to be held by the engine, oldest first.</summary>
    public IReadOnlyList<(long Receipt, LocalCommit Commit)> Unsettled(int rootId)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = UnsettledSql;
            command.Parameters.AddWithValue("$root", rootId);
            using var reader = command.ExecuteReader();
            var commits = new List<(long, LocalCommit)>();
            while (reader.Read())
            {
                commits.Add((reader.GetInt64(0), new LocalCommit(
                    Enum.Parse<LocalCommitKind>(reader.GetString(1)),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    reader.IsDBNull(5) ? null : reader.GetInt64(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    (byte[])reader[7],
                    reader.IsDBNull(8) ? null : reader.GetInt64(8),
                    reader.IsDBNull(9) ? null : reader.GetInt64(9),
                    reader.IsDBNull(10) ? null : reader.GetInt64(10),
                    reader.IsDBNull(11) ? null : (byte[])reader[11],
                    reader.IsDBNull(12) ? null : reader.GetInt64(12))));
            }

            return commits;
        }
    }

    /// <summary>Records a temporary file a download is about to write, returning its record.</summary>
    public long BeginTemporary(int rootId, string parentPath, string name, long identity, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = """
                INSERT INTO temporaries (root_id, parent_path, name, identity, recorded_at) VALUES ($root, $parent, $name, $identity, $at) RETURNING id
                """;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$parent", parentPath);
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$identity", identity);
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    public void EndTemporary(long record)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "DELETE FROM temporaries WHERE id = $id";
            command.Parameters.AddWithValue("$id", record);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>The temporary files of a root that were begun and never ended, as a crash leaves them.</summary>
    public IReadOnlyList<(long Record, string ParentPath, string Name, long Identity)> OpenTemporaries(int rootId)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "SELECT id, parent_path, name, identity FROM temporaries WHERE root_id = $root ORDER BY id";
            command.Parameters.AddWithValue("$root", rootId);
            using var reader = command.ExecuteReader();
            var open = new List<(long, string, string, long)>();
            while (reader.Read())
            {
                open.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3)));
            }

            return open;
        }
    }
}
