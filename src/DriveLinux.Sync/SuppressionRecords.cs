using System.Globalization;

namespace DriveLinux.Sync;

/// <summary>
/// The remote objects whose removal keeps stale evidence of them from bringing them back, for each root and epoch.
/// </summary>
/// <remarks>Kept in the operation journal's database, on its connection and under its lock.</remarks>
public sealed class SuppressionRecords
{
    /// <summary>The removals suppressing stale evidence in a root's epoch.</summary>
    internal const string ActiveSql = "SELECT remote_id FROM suppressions WHERE root_id = $root AND epoch = $epoch AND ended_at IS NULL";

    /// <summary>
    /// A page of the removals suppressing stale evidence in a root's epoch, in the order they were first recorded, after a
    /// row. Every index ends in the row's number, so the active index serves the order with no sort.
    /// </summary>
    internal const string ActivePageSql = """
        SELECT rowid, remote_id FROM suppressions
        WHERE root_id = $root AND epoch = $epoch AND ended_at IS NULL AND rowid > $after ORDER BY rowid LIMIT $limit
        """;

    /// <summary>The most remote objects one statement asks about, well inside SQLite's limit on a statement's parameters.</summary>
    internal const int IdentitiesPerStatement = 500;

    /// <summary>
    /// A batch of the ended suppressions recorded at or before a row, found through the index of ended suppressions alone,
    /// so the removals still suppressing are never read to find them.
    /// </summary>
    internal const string EndedThroughSql = """
        DELETE FROM suppressions WHERE rowid IN (
            SELECT rowid FROM suppressions INDEXED BY suppressions_ended WHERE ended_at IS NOT NULL AND rowid <= $cut LIMIT $batch)
        """;

    private readonly OperationJournal _journal;

    internal SuppressionRecords(OperationJournal journal)
    {
        _journal = journal;
    }

    /// <summary>
    /// Deletes up to a batch of the ended suppressions recorded at or before a row, and returns how many. An ended
    /// suppression keeps nothing from returning, and recording the object again starts a new one; active suppressions
    /// are never deleted.
    /// </summary>
    internal int DeleteSettledThrough(long cut, int batch)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = EndedThroughSql;
            command.Parameters.AddWithValue("$cut", cut);
            command.Parameters.AddWithValue("$batch", batch);
            return command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Records, before a remote removal is sent, that remote evidence about the object must not bring it back while the
    /// root's mapping lasts. Recording again reopens an ended record, since the object was live again to be removed.
    /// </summary>
    public void Record(int rootId, string epoch, string remoteId, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = """
                INSERT INTO suppressions (root_id, epoch, remote_id, recorded_at) VALUES ($root, $epoch, $remote, $at)
                ON CONFLICT (root_id, epoch, remote_id) DO UPDATE SET recorded_at = excluded.recorded_at, ended_at = NULL, ended_because = NULL
                """;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$epoch", epoch);
            command.Parameters.AddWithValue("$remote", remoteId);
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Ends a suppression: the object was restored on the web, or is gone for good and nothing can replay it.</summary>
    public void End(int rootId, string epoch, string remoteId, string because, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = """
                UPDATE suppressions SET ended_at = $at, ended_because = $because
                WHERE root_id = $root AND epoch = $epoch AND remote_id = $remote AND ended_at IS NULL
                """;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$epoch", epoch);
            command.Parameters.AddWithValue("$remote", remoteId);
            command.Parameters.AddWithValue("$because", because);
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Whether this client recorded the removal of a remote object in a root's epoch and nothing has ended the record since.</summary>
    public bool IsActive(int rootId, string epoch, string remoteId)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM suppressions WHERE root_id = $root AND epoch = $epoch AND remote_id = $remote AND ended_at IS NULL";
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$epoch", epoch);
            command.Parameters.AddWithValue("$remote", remoteId);
            return command.ExecuteScalar() is not null;
        }
    }

    /// <summary>
    /// The statement finding which of <paramref name="count"/> remote objects have a suppression active in a root's epoch,
    /// each through the table's key on root, epoch and object, so a batch of changes costs what it carries however many
    /// removals the root has made.
    /// </summary>
    internal static string ActiveAmongSql(int count) =>
        $"SELECT remote_id FROM suppressions WHERE root_id = $root AND epoch = $epoch AND remote_id IN ({string.Join(", ", Enumerable.Range(0, count).Select(index => $"$id{index}"))}) AND ended_at IS NULL";

    /// <summary>Which of the given remote objects have a suppression active in a root's epoch.</summary>
    public IReadOnlySet<string> ActiveAmong(int rootId, string epoch, IReadOnlyCollection<string> remoteIds)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in remoteIds.Distinct(StringComparer.Ordinal).Chunk(IdentitiesPerStatement))
        {
            lock (_journal.Gate)
            {
                using var command = _journal.Connection.CreateCommand();
                command.CommandText = ActiveAmongSql(chunk.Length);
                command.Parameters.AddWithValue("$root", rootId);
                command.Parameters.AddWithValue("$epoch", epoch);
                for (var index = 0; index < chunk.Length; index++)
                {
                    command.Parameters.AddWithValue($"$id{index}", chunk[index]);
                }

                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    ids.Add(reader.GetString(0));
                }
            }
        }

        return ids;
    }

    /// <summary>Up to <paramref name="limit"/> of a root epoch's active suppressions recorded after a row, with their rows.</summary>
    internal IReadOnlyList<(long Row, string RemoteId)> ActivePage(int rootId, string epoch, long after, int limit)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = ActivePageSql;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$epoch", epoch);
            command.Parameters.AddWithValue("$after", after);
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            var page = new List<(long, string)>();
            while (reader.Read())
            {
                page.Add((reader.GetInt64(0), reader.GetString(1)));
            }

            return page;
        }
    }

    /// <summary>
    /// Ends every active suppression outside the given mappings, each a registered root and its current epoch, and returns
    /// how many. A removed root's filter is gone and a rebound root's reads only its new epoch, so nothing reads these
    /// again; ended, they are deleted by compaction like any other ended record.
    /// </summary>
    internal int EndOutside(IReadOnlyCollection<(int RootId, string Epoch)> mappings, string because, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            var current = mappings.Select((_, index) => $"(root_id = $root{index} AND epoch = $epoch{index})").ToArray();
            command.CommandText = $"""
                UPDATE suppressions SET ended_at = $at, ended_because = $because
                WHERE ended_at IS NULL{(current.Length == 0 ? string.Empty : $" AND NOT ({string.Join(" OR ", current)})")}
                """;
            var position = 0;
            foreach (var (rootId, epoch) in mappings)
            {
                command.Parameters.AddWithValue($"$root{position}", rootId);
                command.Parameters.AddWithValue($"$epoch{position}", epoch);
                position++;
            }

            command.Parameters.AddWithValue("$because", because);
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            return command.ExecuteNonQuery();
        }
    }

    /// <summary>The remote objects whose removal is suppressing stale evidence in a root's current epoch.</summary>
    public IReadOnlySet<string> Active(int rootId, string epoch)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = ActiveSql;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$epoch", epoch);
            using var reader = command.ExecuteReader();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                ids.Add(reader.GetString(0));
            }

            return ids;
        }
    }
}
