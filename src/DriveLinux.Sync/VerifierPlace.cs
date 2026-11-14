using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>
/// A folder still to list in a walk: its remote identity, the folder it was queued from, its path from the root by the
/// names Proton listed, which the root's exclusion rules are tested against, and the tries already spent on it.
/// </summary>
public sealed record PendingFolder(string Id, string Parent, string Path, int Tries);

/// <summary>A folder held as a gap of the walk once its tries ran out, with the reason of its last try.</summary>
public sealed record StandingGap(string Folder, string Path, VerifierGapReason Reason);

/// <summary>
/// Where a walk stands: when it began and finished, when a walk of the place last finished, the folders listed and still
/// to list, how often each reason stopped a listing, the folders held as standing gaps, the candidates kept, the
/// differences handed over, and whether a request that joined a whole read left a fresh walk due. A start or finish that
/// cannot be read is null.
/// </summary>
public sealed record VerifierPlaceState(
    DateTimeOffset? BeganAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? LastFinishedAt,
    long Listed,
    long Remaining,
    IReadOnlyDictionary<VerifierGapReason, long> Reasons,
    long StandingGaps,
    long Candidates,
    long HandedOver,
    bool WalkDue);

/// <summary>
/// Where a root's verifier walk stands, in a store of its own in the root's state directory: the walk's epoch and start,
/// the folders still to list in the order they were found, the candidates and standing gaps found so far, and how often
/// each reason stopped a listing. Each listing's outcome commits in one transaction. In write-ahead logging at normal
/// synchronisation a commit survives the process crashing and may roll back after a power loss, the store staying
/// consistent either way (https://www.sqlite.org/pragma.html#pragma_synchronous), so a stop or a crash repeats at most
/// the listing under way, a power loss at most the listings since the last sync, and either costs only time.
/// </summary>
/// <remarks>
/// The store sits beside the engine's in the root's state directory, so it moves with the directory as a whole: a
/// rebinding's new epoch quarantines it with the engine's stores, and a removal archives it with them. Every read and write
/// holds one lock, so a caller on another thread never uses the connection while the walk does.
/// </remarks>
internal sealed class VerifierPlace : IDisposable
{
    /// <summary>The store's name in a root's state directory.</summary>
    public const string FileName = "Verifier.sqlite";

    /// <summary>The store's schema version, kept in SQLite's user version; a place of an older version starts afresh rather than being migrated.</summary>
    public const int SchemaVersion = 4;

    /// <summary>Tries a folder is given before its gap stands for the rest of the walk.</summary>
    public const int MaxTries = 3;

    /// <summary>How long ago a walk may have begun for its place to be resumed when the place is opened; an older walk starts afresh.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private bool _closed;

    private VerifierPlace(string path, TimeProvider time)
    {
        _time = time;
        _connection = new SqliteConnection(SqliteConnections.For(path));
        _connection.Open();
        Execute("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS walk (
                only INTEGER PRIMARY KEY CHECK (only = 1),
                epoch TEXT NOT NULL,
                began_at TEXT NOT NULL,
                finished_at TEXT,
                last_finished_at TEXT,
                listed INTEGER NOT NULL DEFAULT 0,
                handed INTEGER NOT NULL DEFAULT 0,
                walk_due INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS frontier (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                folder TEXT NOT NULL UNIQUE,
                parent TEXT NOT NULL,
                path TEXT NOT NULL,
                tries INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS candidates (
                id TEXT PRIMARY KEY,
                parent TEXT NOT NULL,
                kind TEXT NOT NULL,
                found_at INTEGER NOT NULL,
                ready INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS gaps (
                folder TEXT PRIMARY KEY,
                path TEXT NOT NULL,
                reason TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS reasons (
                reason TEXT PRIMARY KEY,
                count INTEGER NOT NULL);
            """);
        StoreSchema.Stamp(_connection, SchemaVersion);
    }

    /// <summary>Gets when the walk began.</summary>
    public DateTimeOffset BeganAt => Parse(Scalar("SELECT began_at FROM walk") as string) ?? throw new InvalidOperationException("No saved background check was found");

    /// <summary>Gets when the walk listed its last folder, or null while folders remain.</summary>
    public DateTimeOffset? FinishedAt => Parse(Scalar("SELECT finished_at FROM walk") as string);

    /// <summary>
    /// Gets when a walk of this place last finished, kept through a walk begun again, or null when none has since the
    /// place was begun afresh.
    /// </summary>
    public DateTimeOffset? LastFinishedAt => Parse(Scalar("SELECT last_finished_at FROM walk") as string);

    /// <summary>
    /// Gets the folders the walk has listed and compared so far, a folder Proton reported gone when it came to be listed
    /// counting as one of them; a folder whose tries ran out is held as a standing gap instead. Every folder of the walk is
    /// the root or one the engine's store held as a folder when it was queued.
    /// </summary>
    public long Listed => Convert.ToInt64(Scalar("SELECT listed FROM walk"), CultureInfo.InvariantCulture);

    /// <summary>Gets the hand-overs the walk has made to the root's event source, a difference handed over again counting each time.</summary>
    public long HandedOver => Convert.ToInt64(Scalar("SELECT handed FROM walk"), CultureInfo.InvariantCulture);

    /// <summary>Gets whether a request that joined a whole read left a fresh walk due, which the next walk begun clears.</summary>
    public bool WalkDue => Convert.ToInt64(Scalar("SELECT walk_due FROM walk"), CultureInfo.InvariantCulture) != 0;

    /// <summary>
    /// Records that a request joined a whole read, so a fresh walk is due once no read is under way; kept across a stop. A
    /// place already closed, as by a root stopping, records nothing.
    /// </summary>
    public void MarkWalkDue()
    {
        lock (_gate)
        {
            if (!_closed)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE walk SET walk_due = 1";
                command.ExecuteNonQuery();
            }
        }
    }

    /// <summary>
    /// Records differences the client's own guards proved outside any listing as candidates found now, so a reading after
    /// the next pass confirms them or hands them over; one the place holds already keeps its finding.
    /// </summary>
    public void Found(IEnumerable<VerifierCandidate> candidates)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            var foundAt = _time.GetUtcNow().UtcTicks;
            foreach (var candidate in candidates)
            {
                Run(transaction, "INSERT OR IGNORE INTO candidates (id, parent, kind, found_at) VALUES ($id, $parent, $kind, $at)", ("$id", candidate.Id), ("$parent", candidate.Parent), ("$kind", candidate.Kind.ToString()), ("$at", foundAt));
            }

            transaction.Commit();
        }
    }

    /// <summary>Gets the folders still to list.</summary>
    public long Remaining => Convert.ToInt64(Scalar("SELECT COUNT(*) FROM frontier"), CultureInfo.InvariantCulture);

    /// <summary>Gets why the place was set aside and the walk begun afresh when it was opened, or null when it was kept.</summary>
    public string? Restarted { get; private set; }

    /// <summary>
    /// Opens the place in a root's state directory, beginning a walk at the root's remote folder when none is held. A place
    /// that is damaged, cannot be read, was written by a newer build, belongs to another epoch, carries no start that can
    /// be read, or whose walk began more than <see cref="MaxAge"/> ago is set aside, and a fresh walk begins: a walk is
    /// never resumed from a place that cannot be trusted, and never skips a folder.
    /// </summary>
    /// <exception cref="SqliteException">The store could not be opened or written.</exception>
    /// <exception cref="IOException">A place that had to be set aside could not be removed.</exception>
    /// <exception cref="UnauthorizedAccessException">A place that had to be set aside could not be removed.</exception>
    public static VerifierPlace Open(string directory, string epoch, string rootId, TimeProvider time)
    {
        var path = Path.Combine(directory, FileName);
        var restarted = Unusable(path);
        if (restarted is not null)
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
        }

        var place = new VerifierPlace(path, time);
        if (restarted is null && place.Scalar("SELECT COUNT(*) FROM walk") is not 0L)
        {
            restarted = place.Scalar("SELECT epoch FROM walk") as string != epoch ? "the saved background-check progress belongs to an earlier setup of this folder"
                : Parse(place.Scalar("SELECT began_at FROM walk") as string) is not { } began ? "the saved background check has no readable start time"
                : time.GetUtcNow() - began > MaxAge ? "the saved background check began more than seven days ago"
                : null;
            if (restarted is null)
            {
                return place;
            }
        }

        place.Begin(epoch, rootId);
        place.Restarted = restarted;
        return place;
    }

    /// <summary>Why a store cannot be resumed from before anything opens it, or null when it is absent or can be.</summary>
    private static string? Unusable(string path)
    {
        switch (StateIntegrity.Check(path))
        {
            case StoreCondition.Damaged:
                return "the saved background-check data is damaged";
            case StoreCondition.Unreadable:
                return "the saved background-check data couldn't be read";
        }

        try
        {
            return StoreSchema.RefuseNewer(path, SchemaVersion) is > 0 and < SchemaVersion ? "the saved background-check data was written by an older app version" : null;
        }
        catch (StoreFromNewerBuildException)
        {
            return "the saved background-check data was written by a newer app version";
        }
    }

    /// <summary>The folder the walk lists next, or null when none remains.</summary>
    public PendingFolder? Next()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT folder, parent, path, tries FROM frontier ORDER BY seq LIMIT 1";
            using var reader = command.ExecuteReader();
            return reader.Read() ? new PendingFolder(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)) : null;
        }
    }

    /// <summary>
    /// Records a folder listed and compared, or reported gone when it came to be listed: it leaves the walk, its child
    /// folders join the back of it, and its candidates are kept.
    /// </summary>
    public void Compared(PendingFolder folder, IEnumerable<PendingFolder> children, IEnumerable<VerifierCandidate> candidates)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            Run(transaction, "DELETE FROM frontier WHERE folder = $folder", ("$folder", folder.Id));
            foreach (var child in children)
            {
                Run(transaction, "INSERT OR IGNORE INTO frontier (folder, parent, path) VALUES ($folder, $parent, $path)", ("$folder", child.Id), ("$parent", child.Parent), ("$path", child.Path));
            }

            // An object found again later in the walk, as a move between two folders is, keeps its first finding; its
            // identity is the same whichever folder found it.
            var foundAt = _time.GetUtcNow().UtcTicks;
            foreach (var candidate in candidates)
            {
                Run(transaction, "INSERT OR IGNORE INTO candidates (id, parent, kind, found_at) VALUES ($id, $parent, $kind, $at)", ("$id", candidate.Id), ("$parent", candidate.Parent), ("$kind", candidate.Kind.ToString()), ("$at", foundAt));
            }

            Run(transaction, "UPDATE walk SET listed = listed + 1");
            transaction.Commit();
        }
    }

    /// <summary>
    /// Records a listing that said something about the folder itself and could not be compared: the reason is counted,
    /// and the folder goes to the back of the walk, or, once its tries are spent, leaves it as a standing gap.
    /// </summary>
    public void Gap(PendingFolder folder, VerifierGapReason reason)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            Count(transaction, reason);
            Run(transaction, "DELETE FROM frontier WHERE folder = $folder", ("$folder", folder.Id));
            if (folder.Tries + 1 >= MaxTries)
            {
                Run(transaction, "INSERT OR REPLACE INTO gaps (folder, path, reason) VALUES ($folder, $path, $reason)", ("$folder", folder.Id), ("$path", folder.Path), ("$reason", reason.ToString()));
            }
            else
            {
                Run(transaction, "INSERT INTO frontier (folder, parent, path, tries) VALUES ($folder, $parent, $path, $tries)", ("$folder", folder.Id), ("$parent", folder.Parent), ("$path", folder.Path), ("$tries", folder.Tries + 1));
            }

            transaction.Commit();
        }
    }

    /// <summary>Counts a listing stopped by a condition that says nothing about the folder, which stays where it is in the walk.</summary>
    public void Waited(VerifierGapReason reason)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            Count(transaction, reason);
            transaction.Commit();
        }
    }

    /// <summary>Records the walk finished, once, when no folder remains, as the place's last finish too.</summary>
    public void Finish()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "UPDATE walk SET finished_at = $at, last_finished_at = $at WHERE finished_at IS NULL AND NOT EXISTS (SELECT 1 FROM frontier)";
            command.Parameters.AddWithValue("$at", _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Begins the walk again at the root's remote folder, its start read from the clock, keeping the candidates still
    /// waiting for their second reading, their hand-over or their confirmation; the folders still to list, the gaps, the
    /// counts and the finish begin afresh and a walk left due is no longer due, in one transaction.
    /// </summary>
    public void BeginAgain(string rootId)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            Run(transaction, "DELETE FROM frontier; DELETE FROM gaps; DELETE FROM reasons;");
            Run(transaction, "UPDATE walk SET began_at = $at, finished_at = NULL, listed = 0, handed = 0", ("$at", _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)));
            Run(transaction, "INSERT INTO frontier (folder, parent, path) VALUES ($folder, '', '')", ("$folder", rootId));
            Run(transaction, "UPDATE walk SET walk_due = 0");
            transaction.Commit();
        }
    }

    /// <summary>The candidates the walk has found, in the order found.</summary>
    public IReadOnlyList<VerifierCandidate> Candidates()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT id, parent, kind FROM candidates ORDER BY rowid";
            return ReadCandidates(command);
        }
    }

    private static List<VerifierCandidate> ReadCandidates(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var found = new List<VerifierCandidate>();
        while (reader.Read())
        {
            found.Add(new VerifierCandidate(reader.GetString(0), reader.GetString(1), Enum.Parse<VerifierCandidateKind>(reader.GetString(2))));
        }

        return found;
    }

    /// <summary>The candidates not yet ready to hand over that were found before <paramref name="foundBefore"/>, oldest first, at most <paramref name="limit"/>.</summary>
    public IReadOnlyList<VerifierCandidate> Due(DateTimeOffset foundBefore, int limit)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT id, parent, kind FROM candidates WHERE ready = 0 AND found_at < $before ORDER BY rowid LIMIT $limit";
            command.Parameters.AddWithValue("$before", foundBefore.UtcTicks);
            command.Parameters.AddWithValue("$limit", limit);
            return ReadCandidates(command);
        }
    }

    /// <summary>The candidates read again and found still standing, which wait to be handed over, oldest first.</summary>
    public IReadOnlyList<VerifierCandidate> Ready()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT id, parent, kind FROM candidates WHERE ready = 1 ORDER BY rowid";
            return ReadCandidates(command);
        }
    }

    /// <summary>
    /// Records the outcome of reading candidates again, in one transaction: those both sides now agree on leave the walk's
    /// findings, those whose name Proton cannot read leave them counted as unfaithful listings, and those still standing
    /// wait to be handed over.
    /// </summary>
    public void ReadAgain(IEnumerable<string> settled, IEnumerable<string> unreadable, IEnumerable<string> standing)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            foreach (var id in settled)
            {
                Run(transaction, "DELETE FROM candidates WHERE id = $id", ("$id", id));
            }

            foreach (var id in unreadable)
            {
                Run(transaction, "DELETE FROM candidates WHERE id = $id", ("$id", id));
                Count(transaction, VerifierGapReason.Unfaithful);
            }

            foreach (var id in standing)
            {
                Run(transaction, "UPDATE candidates SET ready = 1 WHERE id = $id", ("$id", id));
            }

            transaction.Commit();
        }
    }

    /// <summary>
    /// Records ready candidates given to the root's event source, in one transaction: each is counted as handed over and
    /// stays, due again from now, until a reading after a later pass finds both sides agreeing, so one whose delivery a
    /// stop lost is handed over again. A candidate not ready is left as it is.
    /// </summary>
    /// <remarks>
    /// The source holds what it is given in memory until its next reading delivers it, so the place, not the source, is
    /// what keeps a difference until the engine is shown to hold Proton's state of it.
    /// </remarks>
    public void Handed(IEnumerable<string> ids)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            var handedAt = _time.GetUtcNow().UtcTicks;
            foreach (var id in ids)
            {
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE candidates SET ready = 0, found_at = $at WHERE id = $id AND ready = 1";
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$at", handedAt);
                if (command.ExecuteNonQuery() > 0)
                {
                    Run(transaction, "UPDATE walk SET handed = handed + 1");
                }
            }

            transaction.Commit();
        }
    }

    /// <summary>The folders whose tries ran out, each with the reason of its last try.</summary>
    public IReadOnlyList<StandingGap> StandingGaps()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT folder, path, reason FROM gaps ORDER BY path";
            using var reader = command.ExecuteReader();
            var gaps = new List<StandingGap>();
            while (reader.Read())
            {
                gaps.Add(new StandingGap(reader.GetString(0), reader.GetString(1), Enum.Parse<VerifierGapReason>(reader.GetString(2))));
            }

            return gaps;
        }
    }

    /// <summary>How often each reason stopped a listing in the walk, gaps and waits alike.</summary>
    public IReadOnlyDictionary<VerifierGapReason, long> Reasons()
    {
        lock (_gate)
        {
            return ReadReasons();
        }
    }

    /// <summary>Reads how often each reason stopped a listing, for a caller already holding the place's lock.</summary>
    private Dictionary<VerifierGapReason, long> ReadReasons()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT reason, count FROM reasons";
        using var reader = command.ExecuteReader();
        var counts = new Dictionary<VerifierGapReason, long>();
        while (reader.Read())
        {
            counts[Enum.Parse<VerifierGapReason>(reader.GetString(0))] = reader.GetInt64(1);
        }

        return counts;
    }

    /// <summary>The lock every read, write and closing of the connection takes once the place is open; while it is held, none of them runs.</summary>
    internal Lock Gate => _gate;

    /// <summary>
    /// Where the walk stands, read in one hold of the place's lock so its figures agree with one another, or null once the
    /// place is closed, so a reader racing a root's stop finds no state rather than a closed connection.
    /// </summary>
    public VerifierPlaceState? State()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return null;
            }

            VerifierPlaceState state;
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT began_at, finished_at, last_finished_at, listed, handed,
                        (SELECT COUNT(*) FROM frontier), (SELECT COUNT(*) FROM candidates), (SELECT COUNT(*) FROM gaps), walk_due
                    FROM walk
                    """;
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                {
                    return null;
                }

                state = new VerifierPlaceState(
                    Parse(reader.IsDBNull(0) ? null : reader.GetString(0)),
                    Parse(reader.IsDBNull(1) ? null : reader.GetString(1)),
                    Parse(reader.IsDBNull(2) ? null : reader.GetString(2)),
                    Listed: reader.GetInt64(3),
                    Remaining: reader.GetInt64(5),
                    Reasons: new Dictionary<VerifierGapReason, long>(),
                    StandingGaps: reader.GetInt64(7),
                    Candidates: reader.GetInt64(6),
                    HandedOver: reader.GetInt64(4),
                    WalkDue: reader.GetInt64(8) != 0);
            }

            return state with { Reasons = ReadReasons() };
        }
    }

    /// <summary>Closes the connection once no read or write holds it, so a stop never closes it under one.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            _connection.Dispose();
        }
    }

    private static DateTimeOffset? Parse(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    /// <summary>Empties the place and begins a walk at the root's remote folder, its start read from the clock.</summary>
    private void Begin(string epoch, string rootId)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            Run(transaction, "DELETE FROM walk; DELETE FROM frontier; DELETE FROM candidates; DELETE FROM gaps; DELETE FROM reasons;");
            Run(transaction, "INSERT INTO walk (only, epoch, began_at) VALUES (1, $epoch, $at)", ("$epoch", epoch), ("$at", _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)));
            Run(transaction, "INSERT INTO frontier (folder, parent, path) VALUES ($folder, '', '')", ("$folder", rootId));
            transaction.Commit();
        }
    }

    private void Count(SqliteTransaction transaction, VerifierGapReason reason) =>
        Run(transaction, "INSERT INTO reasons (reason, count) VALUES ($reason, 1) ON CONFLICT (reason) DO UPDATE SET count = count + 1", ("$reason", reason.ToString()));

    private void Run(SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }
    }
}
