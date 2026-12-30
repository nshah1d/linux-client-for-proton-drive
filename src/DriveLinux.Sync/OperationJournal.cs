using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>Where a remote create or revision stands.</summary>
public enum AttemptState
{
    /// <summary>Sent, with no answer yet.</summary>
    Dispatched,

    /// <summary>The service confirmed it.</summary>
    Committed,

    /// <summary>The service rejected it cleanly, so it changed nothing.</summary>
    NotCommitted,

    /// <summary>It may or may not have changed the remote; nothing further is sent for its target until this is proved.</summary>
    Uncertain,

    /// <summary>Proved committed after an uncertain outcome, and taken as the result.</summary>
    Adopted,

    /// <summary>
    /// Its target left the root, into Trash or gone, before its outcome was proved, so whatever it made lies outside the
    /// root and nothing waits on it any more.
    /// </summary>
    Withdrawn,
}

/// <summary>What an attempt was for.</summary>
public enum AttemptKind
{
    CreateFile,
    CreateRevision,
    CreateFolder,
}

/// <summary>One remote create or revision attempt: its identity, target and state.</summary>
public sealed record Attempt(string AttemptId, int RootId, AttemptKind Kind, string Target, string Name, AttemptState State);

/// <summary>Where an admitted operation stands.</summary>
public enum OperationState
{
    /// <summary>Admitted and recorded; nothing has been done for it yet.</summary>
    Accepted,

    /// <summary>Being carried out.</summary>
    Running,

    /// <summary>Waiting on a condition outside the operation, such as storage that is not proved.</summary>
    Blocked,

    /// <summary>Done, with its result.</summary>
    Completed,

    /// <summary>Stopped by request; whatever it had already done stays done, as its result says.</summary>
    Cancelled,

    /// <summary>Ended without doing what it was for, as its result says.</summary>
    Failed,
}

/// <summary>
/// One admitted operation: its identity, kind, root, idempotency key and payload digest, the caller's label, the root's
/// operation generation it was admitted at, where it stands and its result.
/// </summary>
public sealed record OperationRecord(
    string OperationId,
    string Kind,
    int RootId,
    string IdempotencyKey,
    string PayloadDigest,
    string? Caller,
    long Generation,
    OperationState State,
    string? Result,
    DateTimeOffset AdmittedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The outcome of admitting a request: the operation it stands for, and whether it was newly admitted.</summary>
public sealed record Admission(OperationRecord Operation, bool IsNew);

/// <summary>An idempotency key already used for a different request, or a generation the root has moved past.</summary>
public sealed class AdmissionRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>A root's local state moved aside because it could not be trusted, and where it is kept.</summary>
public sealed record QuarantineRecord(int RootId, string Reason, string KeptAt, DateTimeOffset RecordedAt);

/// <summary>The operations that act on a conflict, named as a caller sends them; an action's argument follows its colon.</summary>
public static class ConflictActions
{
    public const string Restore = "resolve_conflict:restore";
    public const string KeepBoth = "resolve_conflict:keep_both";
    public const string Export = "export_recovery";
    public const string Discard = "discard_recovery";
}

/// <summary>
/// What a conflict is between: the remote object and the local one that holds the competing bytes, the SHA-1 of each
/// version, and the operations that can decide it.
/// </summary>
/// <param name="Kind">What raised the conflict: <c>web-deletion</c>, <c>edit-conflict</c> or <c>engine-conflict</c>.</param>
/// <param name="OriginalPath">The path beneath the root the conflicting object had, relative to the root.</param>
/// <param name="KeptPath">Where the competing local bytes are kept: an entry of the recovery area, or an edit-conflict sibling.</param>
/// <param name="RemoteNodeId">The node identifier of the remote object in conflict, or empty where none is known.</param>
/// <param name="LocalIdentity">The identity of the local object at <paramref name="KeptPath"/>.</param>
/// <param name="LocalSha1">The SHA-1 of the kept local bytes, in lowercase hexadecimal.</param>
/// <param name="RemoteSha1">The SHA-1 of the remote version, in lowercase hexadecimal, where the service states it.</param>
/// <param name="Actions">The operations that can decide the conflict, as <see cref="ConflictActions"/> names them.</param>
public sealed record ConflictFacts(
    string Kind,
    string OriginalPath,
    string KeptPath,
    string RemoteNodeId,
    long? LocalIdentity,
    string? LocalSha1,
    string? RemoteSha1,
    IReadOnlyList<string> Actions);

/// <summary>A conflict waiting for an explicit decision, as the journal recorded it from its <see cref="ConflictFacts"/>.</summary>
/// <param name="Id">The conflict's identifier in the journal.</param>
/// <param name="RootId">The root the conflict belongs to.</param>
/// <param name="Kind">What raised the conflict: <c>web-deletion</c>, <c>edit-conflict</c> or <c>engine-conflict</c>.</param>
/// <param name="OriginalPath">The path beneath the root the conflicting object had, relative to the root.</param>
/// <param name="RecoveryPath">Where the competing local bytes are kept: an entry of the recovery area, or an edit-conflict sibling.</param>
/// <param name="RemoteNodeId">The node identifier of the remote object in conflict, or empty where none is known.</param>
/// <param name="RecordedAt">When the journal recorded the conflict.</param>
/// <param name="LocalIdentity">The identity of the local object at <paramref name="RecoveryPath"/>.</param>
/// <param name="LocalSha1">The SHA-1 of the kept local bytes, in lowercase hexadecimal.</param>
/// <param name="RemoteSha1">The SHA-1 of the remote version, in lowercase hexadecimal, where the service states it.</param>
/// <param name="Actions">The operations that can decide the conflict, as <see cref="ConflictActions"/> names them.</param>
public sealed record ConflictRecord(
    long Id,
    int RootId,
    string Kind,
    string OriginalPath,
    string RecoveryPath,
    string RemoteNodeId,
    DateTimeOffset RecordedAt,
    long? LocalIdentity,
    string? LocalSha1,
    string? RemoteSha1,
    IReadOnlyList<string> Actions);

/// <summary>
/// The service's own durable record of what the engine does not keep: remote attempts and their outcomes, download
/// receipts, suppressions, admitted operations, quarantines, conflicts waiting for a decision, retirements and purge
/// tickets. It lives in the state directory and survives the engine's databases being rebuilt.
/// </summary>
/// <remarks>
/// The journal owns the database: its connection, its schema and its migration, and the lock every statement runs
/// under. Each kind of record is reached through its own repository, which holds that kind's statements and nothing
/// else, so no caller is handed every table to reach one; a change spanning two kinds, as a receipt settled with the
/// conflict it left, runs both in one transaction on the journal's connection.
/// </remarks>
public sealed class OperationJournal : IDisposable
{
    /// <summary>The journal's schema version, recorded in the store and refused when a store holds a newer one.</summary>
    public const int SchemaVersion = 1;

    /// <summary>How many of the newest records of each kind are kept once settled, so recent work can still be read back.</summary>
    public const int SettledTail = 10_000;

    /// <summary>How many records a kind gains between compactions, so compacting costs a constant amount per record.</summary>
    internal const int CompactionStride = 1_000;

    /// <summary>
    /// How many records of a kind one statement deletes. Each batch takes the journal's lock on its own, so compacting a
    /// backlog of millions never holds every other user of the journal waiting for all of it.
    /// </summary>
    internal const int CompactionBatch = 10_000;

    private readonly SqliteConnection _connection;
    private readonly int _settledTail;
    private readonly int _compactionStride;
    private readonly (string Table, Func<long, int, int> DeleteSettledThrough)[] _compactions;
    private readonly long[] _compactedAt;
    private readonly object _compacting = new();

    /// <exception cref="StateDamagedException">The journal is damaged or unreadable; it is never replaced automatically.</exception>
    public OperationJournal(string databasePath)
        : this(databasePath, SettledTail, CompactionStride)
    {
    }

    /// <param name="databasePath">The journal's database file, created when absent.</param>
    /// <param name="settledTail">How many of the newest records of each kind are kept once settled.</param>
    /// <param name="compactionStride">How many records a kind gains between compactions.</param>
    /// <exception cref="StateDamagedException">The journal is damaged or unreadable; it is never replaced automatically.</exception>
    internal OperationJournal(string databasePath, int settledTail, int compactionStride)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(settledTail, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(compactionStride, 1);
        _settledTail = settledTail;
        _compactionStride = compactionStride;
        StateIntegrity.RequireSoundOrAbsent(databasePath);
        StoreSchema.RefuseNewer(databasePath, SchemaVersion);
        _connection = new SqliteConnection(SqliteConnections.For(databasePath));
        _connection.Open();
        Execute("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = FULL;
            CREATE TABLE IF NOT EXISTS attempts (
                attempt_id TEXT PRIMARY KEY,
                root_id INTEGER NOT NULL,
                kind TEXT NOT NULL,
                target TEXT NOT NULL,
                name TEXT NOT NULL,
                state TEXT NOT NULL,
                content_sha1 TEXT,
                recorded_at TEXT NOT NULL,
                result_id TEXT,
                result_revision TEXT,
                engine_recorded INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS attempts_by_target ON attempts (root_id, target, name);
            CREATE TABLE IF NOT EXISTS local_commits (
                id INTEGER PRIMARY KEY,
                root_id INTEGER NOT NULL,
                kind TEXT NOT NULL,
                parent_path TEXT NOT NULL,
                name TEXT NOT NULL,
                new_identity INTEGER NOT NULL,
                previous_identity INTEGER,
                previous_name TEXT,
                content_sha1 BLOB NOT NULL,
                recorded_at TEXT NOT NULL,
                settled INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS suppressions (
                root_id INTEGER NOT NULL,
                epoch TEXT NOT NULL,
                remote_id TEXT NOT NULL,
                recorded_at TEXT NOT NULL,
                ended_at TEXT,
                ended_because TEXT,
                PRIMARY KEY (root_id, epoch, remote_id));
            CREATE TABLE IF NOT EXISTS operations (
                operation_id TEXT PRIMARY KEY,
                kind TEXT NOT NULL,
                root_id INTEGER NOT NULL,
                idempotency_key TEXT NOT NULL UNIQUE,
                payload_digest TEXT NOT NULL,
                payload TEXT NOT NULL,
                caller TEXT,
                generation INTEGER NOT NULL,
                state TEXT NOT NULL,
                result TEXT,
                admitted_at TEXT NOT NULL,
                updated_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS root_generations (
                root_id INTEGER PRIMARY KEY,
                generation INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS quarantines (
                id INTEGER PRIMARY KEY,
                root_id INTEGER NOT NULL,
                reason TEXT NOT NULL,
                kept_at TEXT NOT NULL,
                recorded_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS conflicts (
                id INTEGER PRIMARY KEY,
                root_id INTEGER NOT NULL,
                kind TEXT NOT NULL,
                original_path TEXT NOT NULL,
                recovery_path TEXT NOT NULL,
                remote_node_id TEXT NOT NULL,
                recorded_at TEXT NOT NULL,
                decided INTEGER NOT NULL DEFAULT 0,
                decision TEXT,
                local_identity INTEGER,
                local_sha1 TEXT,
                remote_sha1 TEXT,
                actions TEXT NOT NULL DEFAULT '[]');
            CREATE TABLE IF NOT EXISTS retirements (
                root_id INTEGER NOT NULL,
                local_identity INTEGER NOT NULL,
                local_sha1 TEXT NOT NULL,
                remote_id TEXT NOT NULL,
                remote_sha1 TEXT NOT NULL,
                recorded_at TEXT NOT NULL,
                PRIMARY KEY (root_id, local_identity));
            CREATE TABLE IF NOT EXISTS temporaries (
                id INTEGER PRIMARY KEY,
                root_id INTEGER NOT NULL,
                parent_path TEXT NOT NULL,
                name TEXT NOT NULL,
                identity INTEGER NOT NULL,
                recorded_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS purge_tickets (
                ticket_sha256 TEXT PRIMARY KEY,
                root_id INTEGER NOT NULL,
                plan_digest TEXT NOT NULL,
                remote_ids TEXT NOT NULL,
                minted_at TEXT NOT NULL,
                used_at TEXT);
            """);

        // A journal written before receipts held the replaced file's version gains the columns empty; those receipts fall
        // back to the write lease alone. One written before they held its digest and its directory's identity gains those
        // empty: a replaced file whose status change time moved since is then kept, and its directory is sought by path.
        foreach (var (column, type) in new[] { ("previous_size", "INTEGER"), ("previous_modified", "INTEGER"), ("previous_changed", "INTEGER"), ("previous_sha1", "BLOB"), ("parent_identity", "INTEGER") })
        {
            if (!HasColumn("local_commits", column))
            {
                Execute($"ALTER TABLE local_commits ADD COLUMN {column} {type}");
            }
        }

        // A journal written before conflicts named both versions gains the columns empty; its records keep what they hold.
        foreach (var (column, type) in new[] { ("local_identity", "INTEGER"), ("local_sha1", "TEXT"), ("remote_sha1", "TEXT"), ("actions", "TEXT NOT NULL DEFAULT '[]'") })
        {
            if (!HasColumn("conflicts", column))
            {
                Execute($"ALTER TABLE conflicts ADD COLUMN {column} {type}");
            }
        }

        // Every record a pass reads is found through an index on what it still waits for, because the tables also hold
        // settled records, the newest of each kind and every decided conflict: read by a scan, a pass with nothing to do
        // would cost all of them. Each index is built once over an existing journal when it first opens.
        Execute("""
            CREATE INDEX IF NOT EXISTS attempts_by_state ON attempts (state, root_id);
            CREATE INDEX IF NOT EXISTS attempts_unseen ON attempts (engine_recorded, root_id);
            CREATE INDEX IF NOT EXISTS local_commits_unsettled ON local_commits (settled, root_id, id);
            CREATE INDEX IF NOT EXISTS suppressions_active ON suppressions (root_id, epoch, ended_at);
            CREATE INDEX IF NOT EXISTS conflicts_open ON conflicts (decided, root_id, id);
            CREATE INDEX IF NOT EXISTS suppressions_ended ON suppressions (ended_at) WHERE ended_at IS NOT NULL;
            CREATE INDEX IF NOT EXISTS operations_by_state ON operations (state);
            """);

        StoreSchema.Stamp(_connection, SchemaVersion);

        // An attempt still dispatched when the service starts was in flight when it stopped, so its outcome is unknown.
        Execute($"UPDATE attempts SET state = '{AttemptState.Uncertain}' WHERE state = '{AttemptState.Dispatched}'");

        Attempts = new AttemptRecords(this);
        LocalCommits = new LocalCommitRecords(this);
        Suppressions = new SuppressionRecords(this);
        Operations = new AdmittedOperations(this);
        Quarantines = new QuarantineRecords(this);
        Conflicts = new ConflictRecords(this);
        Retirements = new RetirementRecords(this);
        PurgeTickets = new PurgeTickets(this);

        _compactions =
        [
            ("attempts", Attempts.DeleteSettledThrough),
            ("local_commits", LocalCommits.DeleteSettledThrough),
            ("suppressions", Suppressions.DeleteSettledThrough),
            ("operations", Operations.DeleteSettledThrough),
        ];
        _compactedAt = new long[_compactions.Length];

        // A journal kept before settled records were compacted holds the root's whole history; it is compacted once here.
        Compact(force: true);
    }

    public AttemptRecords Attempts { get; }

    public LocalCommitRecords LocalCommits { get; }

    public SuppressionRecords Suppressions { get; }

    public AdmittedOperations Operations { get; }

    public QuarantineRecords Quarantines { get; }

    public ConflictRecords Conflicts { get; }

    public RetirementRecords Retirements { get; }

    public PurgeTickets PurgeTickets { get; }

    /// <summary>The connection every repository's statements run on.</summary>
    internal SqliteConnection Connection => _connection;

    /// <summary>The lock every statement runs under, so one connection is never used by two threads at once.</summary>
    internal object Gate { get; } = new();

    /// <summary>
    /// Makes every write that records intent fail as a full or failing disk does, while the test returns true, so the
    /// effect that intent would have allowed can be shown never to happen.
    /// </summary>
    internal Func<bool>? WriteFault { get; set; }

    public void Dispose() => _connection.Dispose();

    /// <summary>
    /// Deletes the settled records older than the newest <see cref="SettledTail"/> of their kind, once that kind has
    /// gained <see cref="CompactionStride"/> records since it was last compacted, and returns how many were deleted.
    /// </summary>
    /// <remarks>
    /// A settled record governs nothing: a commit's result is held in the engine's own state, a settled receipt's download
    /// is held by the engine, and an ended suppression keeps nothing from returning. Kept, they would make the journal's
    /// size follow the root's history rather than its pending work. Whatever still governs is kept at any age: uncertain
    /// and dispatched attempts, commits the engine has not recorded, unsettled receipts and active suppressions, and every
    /// admitted operation, conflict, quarantine and purge ticket. Each kind is compacted by its own index, so the work
    /// follows what is deleted, and the stride keeps a pass that records little from compacting at all. A compaction that
    /// leaves most of the file free gives the space back, so the file follows what the journal holds, not what it once held.
    /// </remarks>
    public int CompactSettled() => Compact(force: false);

    /// <summary>Fails a write that records intent, as a full or failing disk does, while <see cref="WriteFault"/> asks.</summary>
    internal void FaultIfRequested()
    {
        if (WriteFault?.Invoke() == true)
        {
            throw new SqliteException("disk I/O error", 10);
        }
    }

    /// <summary>Runs one statement that sets a value on the row with an identifier.</summary>
    internal void Update(string sql, long id, string? value)
    {
        lock (Gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    private int Compact(bool force)
    {
        lock (_compacting)
        {
            var deleted = 0;
            for (var kind = 0; kind < _compactions.Length; kind++)
            {
                var (table, deleteSettledThrough) = _compactions[kind];
                var newest = Scalar($"SELECT COALESCE(MAX(rowid), 0) FROM {table}");
                if (!force && newest - _compactedAt[kind] < _compactionStride)
                {
                    continue;
                }

                // Rows take the next number after the highest in their table, and the newest rows are never deleted, so a
                // row's number orders it among every row of its kind.
                _compactedAt[kind] = newest;
                if (newest <= _settledTail)
                {
                    continue;
                }

                int batch;
                do
                {
                    batch = deleteSettledThrough(newest - _settledTail, CompactionBatch);
                    deleted += batch;
                }
                while (batch > 0);
            }

            // SQLite keeps freed pages for later rows, so a journal that once held a large backlog would keep its size.
            // Once most of the file is free it is rewritten, which copies only the pages still in use: fewer than half.
            lock (Gate)
            {
                if (deleted > 0 && Scalar("PRAGMA freelist_count") * 2 > Scalar("PRAGMA page_count"))
                {
                    Execute("VACUUM");
                }
            }

            return deleted;
        }
    }

    private long Scalar(string sql)
    {
        lock (Gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    private bool HasColumn(string table, string column)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $column";
        command.Parameters.AddWithValue("$column", column);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
