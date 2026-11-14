using System.Globalization;

namespace DriveLinux.Sync;

/// <summary>
/// The remote creates and revisions sent for each root: each recorded before it is sent, so a crash while it is in
/// flight leaves it uncertain rather than forgotten, and settled with what it produced.
/// </summary>
/// <remarks>Kept in the operation journal's database, on its connection and under its lock.</remarks>
public sealed class AttemptRecords
{
    /// <summary>The committed or adopted attempts the engine has not yet recorded, read after every pass that settles.</summary>
    internal const string CommitsNotSeenSql = """
        SELECT attempt_id, root_id, kind, target, name, state, result_id, result_revision FROM attempts
        WHERE engine_recorded = 0 AND root_id = $root AND state IN ($committed, $adopted) AND result_id IS NOT NULL
        """;

    /// <summary>A root's uncertain attempts, read after every quiet pass.</summary>
    internal const string UncertainForRootSql = "SELECT attempt_id, root_id, kind, target, name, state FROM attempts WHERE state = $state AND root_id = $root";

    /// <summary>A batch of the commits whose result the engine holds, recorded at or before a row.</summary>
    internal const string SeenCommitsThroughSql = """
        DELETE FROM attempts WHERE rowid IN (
            SELECT rowid FROM attempts WHERE engine_recorded = 1 AND state IN ($committed, $adopted) AND rowid <= $cut LIMIT $batch)
        """;

    /// <summary>A batch of the attempts that changed nothing or were withdrawn, recorded at or before a row.</summary>
    internal const string EndedThroughSql = """
        DELETE FROM attempts WHERE rowid IN (SELECT rowid FROM attempts WHERE state IN ($notCommitted, $withdrawn) AND rowid <= $cut LIMIT $batch)
        """;

    private readonly OperationJournal _journal;

    internal AttemptRecords(OperationJournal journal)
    {
        _journal = journal;
    }

    /// <summary>Records an attempt before it is sent, so a crash while it is in flight leaves it uncertain rather than forgotten.</summary>
    public void Dispatch(Attempt attempt, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = """
                INSERT INTO attempts (attempt_id, root_id, kind, target, name, state, recorded_at)
                VALUES ($id, $root, $kind, $target, $name, $state, $at)
                """;
            command.Parameters.AddWithValue("$id", attempt.AttemptId);
            command.Parameters.AddWithValue("$root", attempt.RootId);
            command.Parameters.AddWithValue("$kind", attempt.Kind.ToString());
            command.Parameters.AddWithValue("$target", attempt.Target);
            command.Parameters.AddWithValue("$name", attempt.Name);
            command.Parameters.AddWithValue("$state", AttemptState.Dispatched.ToString());
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
    }

    public void Settle(string attemptId, AttemptState state)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "UPDATE attempts SET state = $state WHERE attempt_id = $id";
            command.Parameters.AddWithValue("$state", state.ToString());
            command.Parameters.AddWithValue("$id", attemptId);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Settles an attempt whose effect is known to exist, with the remote node and revision it produced, so its result can
    /// later be matched against what the engine recorded.
    /// </summary>
    public void SettleWithResult(string attemptId, AttemptState state, string resultId, string? resultRevision)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "UPDATE attempts SET state = $state, result_id = $result, result_revision = $revision WHERE attempt_id = $id";
            command.Parameters.AddWithValue("$state", state.ToString());
            command.Parameters.AddWithValue("$result", resultId);
            command.Parameters.AddWithValue("$revision", (object?)resultRevision ?? DBNull.Value);
            command.Parameters.AddWithValue("$id", attemptId);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Committed or adopted attempts not yet seen in the engine's own record, with their results.</summary>
    public IReadOnlyList<(Attempt Attempt, string ResultId, string? ResultRevision)> CommitsNotSeenByEngine(int rootId)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = CommitsNotSeenSql;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$committed", AttemptState.Committed.ToString());
            command.Parameters.AddWithValue("$adopted", AttemptState.Adopted.ToString());
            using var reader = command.ExecuteReader();
            var commits = new List<(Attempt, string, string?)>();
            while (reader.Read())
            {
                commits.Add((
                    new Attempt(reader.GetString(0), reader.GetInt32(1), Enum.Parse<AttemptKind>(reader.GetString(2)), reader.GetString(3), reader.GetString(4), Enum.Parse<AttemptState>(reader.GetString(5))),
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }

            return commits;
        }
    }

    /// <summary>
    /// The newest committed or adopted attempt for each node of a root, by the node it produced or revised. Only the newest
    /// revision of a node can be one the engine has not caught up with; every earlier one was followed by a later write.
    /// </summary>
    public IReadOnlyDictionary<string, string> NewestCommitOfEachNode(int rootId)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = """
                SELECT result_id, attempt_id, MAX(recorded_at) FROM attempts
                WHERE root_id = $root AND state IN ($committed, $adopted) AND result_id IS NOT NULL GROUP BY result_id
                """;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$committed", AttemptState.Committed.ToString());
            command.Parameters.AddWithValue("$adopted", AttemptState.Adopted.ToString());
            using var reader = command.ExecuteReader();
            var newest = new Dictionary<string, string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                newest[reader.GetString(0)] = reader.GetString(1);
            }

            return newest;
        }
    }

    /// <summary>
    /// Marks attempts' results as held by the engine, after which nothing about them remains to resolve. They are marked
    /// in one transaction, because a seed leaves a commit for every file and one synced write each would cost the seed a
    /// write and a sync per file; a marking lost to a crash is read from the engine again at the next pass.
    /// </summary>
    public void MarkSeenByEngine(IReadOnlyCollection<string> attemptIds)
    {
        if (attemptIds.Count == 0)
        {
            return;
        }

        lock (_journal.Gate)
        {
            using var transaction = _journal.Connection.BeginTransaction();
            using var command = _journal.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE attempts SET engine_recorded = 1 WHERE attempt_id = $id";
            var id = command.Parameters.AddWithValue("$id", string.Empty);
            foreach (var attemptId in attemptIds)
            {
                id.Value = attemptId;
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>Records the SHA-1 of the content an attempt sent, so its adoption can require the same digest.</summary>
    public void RecordContentDigest(string attemptId, ReadOnlyMemory<byte> sha1)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "UPDATE attempts SET content_sha1 = $sha1 WHERE attempt_id = $id";
            command.Parameters.AddWithValue("$sha1", Convert.ToHexStringLower(sha1.Span));
            command.Parameters.AddWithValue("$id", attemptId);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>The SHA-1 recorded for an attempt's content, or null if none was recorded.</summary>
    public string? ContentDigest(string attemptId)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "SELECT content_sha1 FROM attempts WHERE attempt_id = $id";
            command.Parameters.AddWithValue("$id", attemptId);
            return command.ExecuteScalar() as string;
        }
    }

    /// <summary>Uncertain attempts for one target and name, newest first.</summary>
    public IReadOnlyList<Attempt> Uncertain(int rootId, string target, string name) =>
        Query(
            "SELECT attempt_id, root_id, kind, target, name, state FROM attempts WHERE root_id = $root AND target = $target AND name = $name AND state = $state ORDER BY recorded_at DESC",
            ("$root", rootId),
            ("$target", target),
            ("$name", name),
            ("$state", AttemptState.Uncertain.ToString()));

    public IReadOnlyList<Attempt> UncertainForRoot(int rootId) =>
        Query(
            UncertainForRootSql,
            ("$root", rootId),
            ("$state", AttemptState.Uncertain.ToString()));

    public IReadOnlyList<Attempt> All(int rootId) =>
        Query("SELECT attempt_id, root_id, kind, target, name, state FROM attempts WHERE root_id = $root ORDER BY recorded_at", ("$root", rootId));

    /// <summary>
    /// Deletes up to a batch of each kind of settled attempt recorded at or before a row, and returns how many: commits
    /// whose result the engine holds, and attempts that changed nothing or were withdrawn. Nothing reads them once
    /// settled; dispatched and uncertain attempts, and commits the engine has not recorded, are never deleted.
    /// </summary>
    internal int DeleteSettledThrough(long cut, int batch)
    {
        lock (_journal.Gate)
        {
            return Delete(SeenCommitsThroughSql, cut, batch, ("$committed", AttemptState.Committed), ("$adopted", AttemptState.Adopted))
                + Delete(EndedThroughSql, cut, batch, ("$notCommitted", AttemptState.NotCommitted), ("$withdrawn", AttemptState.Withdrawn));
        }
    }

    private int Delete(string sql, long cut, int batch, params (string Name, AttemptState State)[] states)
    {
        using var command = _journal.Connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$cut", cut);
        command.Parameters.AddWithValue("$batch", batch);
        foreach (var (name, state) in states)
        {
            command.Parameters.AddWithValue(name, state.ToString());
        }

        return command.ExecuteNonQuery();
    }

    private List<Attempt> Query(string sql, params (string Name, object Value)[] parameters)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            using var reader = command.ExecuteReader();
            var attempts = new List<Attempt>();
            while (reader.Read())
            {
                attempts.Add(new Attempt(
                    reader.GetString(0),
                    reader.GetInt32(1),
                    Enum.Parse<AttemptKind>(reader.GetString(2)),
                    reader.GetString(3),
                    reader.GetString(4),
                    Enum.Parse<AttemptState>(reader.GetString(5))));
            }

            return attempts;
        }
    }
}
