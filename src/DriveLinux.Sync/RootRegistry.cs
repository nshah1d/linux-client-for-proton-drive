using System.Globalization;
using DriveLinux.Local;
using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>
/// A root as registered: its storage binding, the remote folder it maps to, whether it is paused, the epoch of its
/// current mapping, and the operation that added it, if one did. A new epoch starts at registration and at every
/// rebinding, and state from any other epoch never drives the root.
/// </summary>
public sealed record RegisteredRoot(int Id, LocalRootBinding Binding, string RemoteRootId, bool Paused, string Epoch = "", string? AddedBy = null);

/// <summary>
/// A root taken out of synchronisation: where it was, what it mapped to, where its state was archived, why it was
/// retired, and the operation that retired it, if one did.
/// </summary>
public sealed record RetiredRoot(int Id, string Path, string RemoteRootId, string Epoch, DateTimeOffset RetiredAt, string Archive, string Cause = RetiredRoot.Removed, string? OperationId = null)
{
    /// <summary>Removed by request.</summary>
    public const string Removed = "removed";

    /// <summary>Withdrawn because the root could not be started after it was registered; nothing of it was ever synchronised.</summary>
    public const string AddFailed = "add_failed";
}

/// <summary>A registration that would make two roots overlap or map one remote folder twice.</summary>
public sealed class RootRegistrationException : Exception
{
    public RootRegistrationException()
    {
    }

    public RootRegistrationException(string message)
        : base(message)
    {
    }

    public RootRegistrationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The durable list of roots and their remote destinations, kept in the service's state directory so a restart finds
/// the same storage and the same remote folder for every root.
/// </summary>
/// <remarks>
/// Each root's row is the authority for where it stands in its lifecycle. A root is registered with its adoption
/// pending, and only the transaction that records which files are held for adoption settles it, so a stop at any point
/// before that leaves the root to be adopted again rather than synchronised without its holds. A retired root's row
/// records the operation that retired it, so a stop between its retirement and the rest of its removal is completed
/// from the row at the next start.
/// </remarks>
public sealed class RootRegistry : IDisposable
{
    /// <summary>The registry's schema version, recorded in the store and refused when a store holds a newer one.</summary>
    public const int SchemaVersion = 1;

    private readonly SqliteConnection _connection;
    private readonly object _gate = new();

    /// <exception cref="StateDamagedException">The registry is damaged or unreadable; it is never replaced automatically.</exception>
    public RootRegistry(string databasePath)
    {
        StateIntegrity.RequireSoundOrAbsent(databasePath);
        StoreSchema.RefuseNewer(databasePath, SchemaVersion);
        _connection = new SqliteConnection(SqliteConnections.For(databasePath));
        _connection.Open();
        Execute("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = FULL;
            CREATE TABLE IF NOT EXISTS roots (
                id INTEGER PRIMARY KEY,
                local_path TEXT NOT NULL UNIQUE,
                root_node_id INTEGER NOT NULL,
                file_system_id INTEGER NOT NULL,
                remote_root_id TEXT NOT NULL UNIQUE,
                paused INTEGER NOT NULL DEFAULT 0,
                registered_at TEXT NOT NULL,
                epoch TEXT NOT NULL,
                adoption TEXT NOT NULL DEFAULT 'settled',
                added_by TEXT);
            CREATE TABLE IF NOT EXISTS adoption_holds (
                root_id INTEGER NOT NULL REFERENCES roots (id),
                local_path TEXT NOT NULL,
                PRIMARY KEY (root_id, local_path));
            CREATE TABLE IF NOT EXISTS exclusion_rules (
                root_id INTEGER NOT NULL REFERENCES roots (id),
                position INTEGER NOT NULL,
                pattern TEXT NOT NULL,
                PRIMARY KEY (root_id, position));
            CREATE TABLE IF NOT EXISTS bandwidth_limits (
                direction TEXT PRIMARY KEY CHECK (direction IN ('upload', 'download')),
                bytes_per_second INTEGER NOT NULL CHECK (bytes_per_second >= 0));
            CREATE TABLE IF NOT EXISTS retired_roots (
                id INTEGER PRIMARY KEY,
                local_path TEXT NOT NULL,
                remote_root_id TEXT NOT NULL,
                epoch TEXT NOT NULL,
                retired_at TEXT NOT NULL,
                archive TEXT NOT NULL,
                cause TEXT NOT NULL DEFAULT 'removed',
                operation_id TEXT);
            """);
        AddColumn("roots", "adoption", "TEXT NOT NULL DEFAULT 'settled'");
        AddColumn("roots", "added_by", "TEXT");
        AddColumn("retired_roots", "cause", "TEXT NOT NULL DEFAULT 'removed'");
        AddColumn("retired_roots", "operation_id", "TEXT");
        AddColumn("roots", "naming", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("roots", "paused_until", "TEXT");
        StoreSchema.Stamp(_connection, SchemaVersion);
    }

    /// <summary>
    /// Records a root with its adoption pending, refusing one that is, contains or lies inside an existing root, by
    /// path or by where it lies on its storage, or that maps to a remote folder already mapped, because two planners
    /// over one tree would each see the other's changes as their own. The new root takes an identifier no root has ever
    /// held, retired ones included, because the journal keeps a removed root's operations, receipts and suppressions
    /// under its identifier and none of them may ever apply to another root.
    /// </summary>
    /// <param name="binding">The storage the root is bound to.</param>
    /// <param name="remoteRootId">The node identifier of the Proton folder the root synchronises with.</param>
    /// <param name="registeredAt">When the root is registered, recorded with it.</param>
    /// <param name="addedBy">The operation adding the root, which the next start settles from this row if a stop interrupts it.</param>
    /// <param name="exclusions">
    /// The root's exclusion rules, recorded in the same transaction as the root, so no start ever finds the root without
    /// them and its first pass already leaves out what they name.
    /// </param>
    public RegisteredRoot Register(LocalRootBinding binding, string remoteRootId, DateTimeOffset registeredAt, string? addedBy = null, IReadOnlyList<string>? exclusions = null)
    {
        lock (_gate)
        {
            RefuseConflicts(binding, remoteRootId);
            var epoch = NewEpoch();
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO roots (id, local_path, root_node_id, file_system_id, remote_root_id, registered_at, epoch, adoption, added_by)
                VALUES (
                    1 + MAX(COALESCE((SELECT MAX(id) FROM roots), 0), COALESCE((SELECT MAX(id) FROM retired_roots), 0)),
                    $path, $node, $fs, $remote, $at, $epoch, 'pending', $added)
                RETURNING id
                """;
            command.Parameters.AddWithValue("$path", binding.Path);
            command.Parameters.AddWithValue("$node", binding.RootNodeId);
            command.Parameters.AddWithValue("$fs", unchecked((long)binding.FileSystemId));
            command.Parameters.AddWithValue("$remote", remoteRootId);
            command.Parameters.AddWithValue("$at", registeredAt.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$epoch", epoch);
            command.Parameters.AddWithValue("$added", (object?)addedBy ?? DBNull.Value);
            var id = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            var patterns = exclusions ?? [];
            for (var position = 0; position < patterns.Count; position++)
            {
                using var insert = _connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO exclusion_rules (root_id, position, pattern) VALUES ($root, $position, $pattern)";
                insert.Parameters.AddWithValue("$root", id);
                insert.Parameters.AddWithValue("$position", position);
                insert.Parameters.AddWithValue("$pattern", patterns[position]);
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
            return new RegisteredRoot(id, binding, remoteRootId, Paused: false, epoch, addedBy);
        }
    }

    /// <summary>
    /// Refuses a registration that would overlap a registered root or map a remote folder already mapped, without
    /// recording anything, so a plan can be checked before it is committed.
    /// </summary>
    /// <exception cref="RootRegistrationException">The registration would overlap a root or map a folder twice.</exception>
    public void RefuseConflicts(LocalRootBinding binding, string remoteRootId)
    {
        lock (_gate)
        {
            var placement = Place(binding.Path);
            foreach (var existing in Roots())
            {
                if (Overlaps(existing.Binding.Path, binding.Path) || PlacedOverlap(existing.Binding.Path, placement))
                {
                    throw new RootRegistrationException($"Can't sync {binding.Path}: it overlaps the synced folder {existing.Binding.Path}");
                }

                if (existing.RemoteRootId == remoteRootId)
                {
                    throw new RootRegistrationException($"This Proton Drive folder already syncs with {existing.Binding.Path}");
                }
            }
        }
    }

    /// <summary>
    /// Refuses binding a root to storage that is, contains or lies inside any other registered root, without recording
    /// anything, so a rebinding's plan can be checked before it is committed.
    /// </summary>
    /// <exception cref="RootRegistrationException">The storage would overlap another root.</exception>
    public void RefuseOverlap(LocalRootBinding binding, int exceptRootId)
    {
        lock (_gate)
        {
            var placement = Place(binding.Path);
            foreach (var existing in Roots().Where(root => root.Id != exceptRootId))
            {
                if (Overlaps(existing.Binding.Path, binding.Path) || PlacedOverlap(existing.Binding.Path, placement))
                {
                    throw new RootRegistrationException($"Can't sync {binding.Path}: it overlaps the synced folder {existing.Binding.Path}");
                }
            }
        }
    }

    /// <summary>
    /// Removes a root from the registry and records it as retired, with where its state is archived, why, and the
    /// operation that retired it, in one transaction. Its identifier is never given to another root.
    /// </summary>
    /// <exception cref="RootRegistrationException">No root has the identifier.</exception>
    public RetiredRoot Retire(int rootId, string archive, DateTimeOffset retiredAt, string cause = RetiredRoot.Removed, string? operationId = null)
    {
        lock (_gate)
        {
            var root = Roots().SingleOrDefault(candidate => candidate.Id == rootId) ?? throw new RootRegistrationException($"No synced folder has the number {rootId}");
            using var transaction = _connection.BeginTransaction();
            foreach (var sql in new[]
            {
                "INSERT INTO retired_roots (id, local_path, remote_root_id, epoch, retired_at, archive, cause, operation_id) SELECT id, local_path, remote_root_id, epoch, $at, $archive, $cause, $operation FROM roots WHERE id = $id",
                "DELETE FROM adoption_holds WHERE root_id = $id",
                "DELETE FROM exclusion_rules WHERE root_id = $id",
                "DELETE FROM roots WHERE id = $id",
            })
            {
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("$id", rootId);
                command.Parameters.AddWithValue("$at", retiredAt.ToString("O", CultureInfo.InvariantCulture));
                command.Parameters.AddWithValue("$archive", archive);
                command.Parameters.AddWithValue("$cause", cause);
                command.Parameters.AddWithValue("$operation", (object?)operationId ?? DBNull.Value);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
            return new RetiredRoot(rootId, root.Binding.Path, root.RemoteRootId, root.Epoch, retiredAt, archive, cause, operationId);
        }
    }

    public IReadOnlyList<RetiredRoot> Retired()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT id, local_path, remote_root_id, epoch, retired_at, archive, cause, operation_id FROM retired_roots ORDER BY id";
            using var reader = command.ExecuteReader();
            var retired = new List<RetiredRoot>();
            while (reader.Read())
            {
                retired.Add(new RetiredRoot(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }

            return retired;
        }
    }

    /// <summary>
    /// Binds a registered root to different storage, which starts a new epoch with its adoption pending, so nothing
    /// recorded about the previous storage drives the new one. The same overlap rule as registration applies.
    /// </summary>
    /// <param name="rootId">The registered root to bind.</param>
    /// <param name="binding">The storage it is bound to from now on.</param>
    /// <param name="epoch">The new epoch, unique to this rebinding, or null for a fresh one.</param>
    public RegisteredRoot Rebind(int rootId, LocalRootBinding binding, string? epoch = null)
    {
        lock (_gate)
        {
            var current = Roots().SingleOrDefault(root => root.Id == rootId) ?? throw new RootRegistrationException($"No synced folder has the number {rootId}");
            RefuseOverlap(binding, rootId);
            epoch ??= NewEpoch();
            using var command = _connection.CreateCommand();
            command.CommandText = """
                UPDATE roots SET local_path = $path, root_node_id = $node, file_system_id = $fs, epoch = $epoch, adoption = 'pending' WHERE id = $id
                """;
            command.Parameters.AddWithValue("$path", binding.Path);
            command.Parameters.AddWithValue("$node", binding.RootNodeId);
            command.Parameters.AddWithValue("$fs", unchecked((long)binding.FileSystemId));
            command.Parameters.AddWithValue("$epoch", epoch);
            command.Parameters.AddWithValue("$id", rootId);
            command.ExecuteNonQuery();
            ReleaseAdoptionHolds(rootId);
            return current with { Binding = binding, Epoch = epoch };
        }
    }

    public IReadOnlyList<RegisteredRoot> Roots()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT id, local_path, root_node_id, file_system_id, remote_root_id, paused, epoch, added_by FROM roots ORDER BY id";
            using var reader = command.ExecuteReader();
            var roots = new List<RegisteredRoot>();
            while (reader.Read())
            {
                roots.Add(new RegisteredRoot(
                    reader.GetInt32(0),
                    new LocalRootBinding(reader.GetString(1), reader.GetInt64(2), unchecked((ulong)reader.GetInt64(3))),
                    reader.GetString(4),
                    reader.GetInt64(5) != 0,
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }

            return roots;
        }
    }

    /// <summary>Pauses or resumes a root; a pause may name the time it ends, recorded with it so a restart keeps it.</summary>
    public void SetPaused(int rootId, bool paused, DateTimeOffset? until = null)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "UPDATE roots SET paused = $paused, paused_until = $until WHERE id = $id";
            command.Parameters.AddWithValue("$paused", paused ? 1 : 0);
            command.Parameters.AddWithValue("$until", paused && until is { } end ? end.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            command.Parameters.AddWithValue("$id", rootId);
            if (command.ExecuteNonQuery() != 1)
            {
                throw new RootRegistrationException($"No synced folder has the number {rootId}");
            }
        }
    }

    /// <summary>Records files held back for adoption, so a restart during the first synchronisation keeps holding them.</summary>
    public void HoldForAdoption(int rootId, IEnumerable<string> relativePaths) => Hold(rootId, relativePaths, settleAdoption: false);

    /// <summary>
    /// Records the files held back by a root's adoption and settles the adoption, in one transaction, so the root is
    /// never left adopted without its holds or holding files for an adoption that never finished.
    /// </summary>
    public void SettleAdoption(int rootId, IEnumerable<string> relativePaths) => Hold(rootId, relativePaths, settleAdoption: true);

    /// <summary>Records that a root must be compared with its remote folder before its next pass, as when its state was rebuilt.</summary>
    /// <exception cref="RootRegistrationException">No root has the identifier.</exception>
    public void MarkAdoptionPending(int rootId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "UPDATE roots SET adoption = 'pending' WHERE id = $id";
            command.Parameters.AddWithValue("$id", rootId);
            if (command.ExecuteNonQuery() != 1)
            {
                throw new RootRegistrationException($"No synced folder has the number {rootId}");
            }
        }
    }

    /// <summary>Whether a root's adoption is still to be made.</summary>
    public bool AdoptionPending(int rootId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT adoption FROM roots WHERE id = $id";
            command.Parameters.AddWithValue("$id", rootId);
            return command.ExecuteScalar() is "pending";
        }
    }

    /// <summary>When a root's pause ends, or null for a root not paused or paused until resumed.</summary>
    public DateTimeOffset? PausedUntil(int rootId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT paused_until FROM roots WHERE id = $root";
            command.Parameters.AddWithValue("$root", rootId);
            return command.ExecuteScalar() is string text ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null;
        }
    }

    /// <summary>The version of the client's naming a root's engine state was written under; 0 before versions were kept.</summary>
    public int Naming(int rootId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT naming FROM roots WHERE id = $root";
            command.Parameters.AddWithValue("$root", rootId);
            return Convert.ToInt32(command.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Records the naming a root's engine state is brought to.</summary>
    public void SetNaming(int rootId, int naming)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "UPDATE roots SET naming = $naming WHERE id = $root";
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$naming", naming);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>The service's upload and download limits in bytes per second, zero for none.</summary>
    public (long Upload, long Download) BandwidthLimits()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT direction, bytes_per_second FROM bandwidth_limits";
            using var reader = command.ExecuteReader();
            long upload = 0, download = 0;
            while (reader.Read())
            {
                if (reader.GetString(0) == "upload")
                {
                    upload = reader.GetInt64(1);
                }
                else
                {
                    download = reader.GetInt64(1);
                }
            }

            return (upload, download);
        }
    }

    /// <summary>Replaces both limits in one transaction, so a restart never finds one changed without the other.</summary>
    public void SetBandwidthLimits(long upload, long download)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            foreach (var (direction, value) in new[] { ("upload", upload), ("download", download) })
            {
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO bandwidth_limits (direction, bytes_per_second) VALUES ($direction, $value) ON CONFLICT (direction) DO UPDATE SET bytes_per_second = excluded.bytes_per_second";
                command.Parameters.AddWithValue("$direction", direction);
                command.Parameters.AddWithValue("$value", value);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>A root's exclusion rules, in the order they were given.</summary>
    public IReadOnlyList<string> ExclusionPatterns(int rootId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT pattern FROM exclusion_rules WHERE root_id = $root ORDER BY position";
            command.Parameters.AddWithValue("$root", rootId);
            using var reader = command.ExecuteReader();
            var patterns = new List<string>();
            while (reader.Read())
            {
                patterns.Add(reader.GetString(0));
            }

            return patterns;
        }
    }

    /// <summary>
    /// Replaces a root's exclusion rules and records the files the change newly includes that are held back for
    /// adoption, in one transaction, so a restart never finds the new rules without their holds or the holds without
    /// the rules that made them.
    /// </summary>
    public void SetExclusions(int rootId, IReadOnlyList<string> patterns, IEnumerable<string> adoptionHolds)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            using (var clear = _connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM exclusion_rules WHERE root_id = $root";
                clear.Parameters.AddWithValue("$root", rootId);
                clear.ExecuteNonQuery();
            }

            for (var position = 0; position < patterns.Count; position++)
            {
                using var insert = _connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO exclusion_rules (root_id, position, pattern) VALUES ($root, $position, $pattern)";
                insert.Parameters.AddWithValue("$root", rootId);
                insert.Parameters.AddWithValue("$position", position);
                insert.Parameters.AddWithValue("$pattern", patterns[position]);
                insert.ExecuteNonQuery();
            }

            foreach (var path in adoptionHolds)
            {
                using var hold = _connection.CreateCommand();
                hold.Transaction = transaction;
                hold.CommandText = "INSERT OR IGNORE INTO adoption_holds (root_id, local_path) VALUES ($root, $path)";
                hold.Parameters.AddWithValue("$root", rootId);
                hold.Parameters.AddWithValue("$path", path);
                hold.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    public IReadOnlyList<string> AdoptionHolds(int rootId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT local_path FROM adoption_holds WHERE root_id = $root ORDER BY local_path";
            command.Parameters.AddWithValue("$root", rootId);
            using var reader = command.ExecuteReader();
            var paths = new List<string>();
            while (reader.Read())
            {
                paths.Add(reader.GetString(0));
            }

            return paths;
        }
    }

    public void ReleaseAdoptionHolds(int rootId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM adoption_holds WHERE root_id = $root";
            command.Parameters.AddWithValue("$root", rootId);
            command.ExecuteNonQuery();
        }
    }

    public void Dispose() => _connection.Dispose();

    private void Hold(int rootId, IEnumerable<string> relativePaths, bool settleAdoption)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            foreach (var path in relativePaths)
            {
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT OR IGNORE INTO adoption_holds (root_id, local_path) VALUES ($root, $path)";
                command.Parameters.AddWithValue("$root", rootId);
                command.Parameters.AddWithValue("$path", path);
                command.ExecuteNonQuery();
            }

            if (settleAdoption)
            {
                using var settle = _connection.CreateCommand();
                settle.Transaction = transaction;
                settle.CommandText = "UPDATE roots SET adoption = 'settled' WHERE id = $root";
                settle.Parameters.AddWithValue("$root", rootId);
                settle.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>Adds a column a registry written before it existed lacks, with the value every existing row takes.</summary>
    private void AddColumn(string table, string column, string definition)
    {
        using var check = _connection.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $column";
        check.Parameters.AddWithValue("$column", column);
        if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
        }
    }

    /// <summary>
    /// Where the directory at a path lies on its storage, or null when none is there, so two paths reaching one tree
    /// through different mounts are compared as the directories they are.
    /// </summary>
    /// <exception cref="RootRegistrationException">The directory exists but where it lies could not be read.</exception>
    internal static PhysicalPlacement? Place(string path, bool followLinks = false)
    {
        try
        {
            return PhysicalPlacement.Of(path, followLinks);
        }
        catch (IOException exception)
        {
            throw new RootRegistrationException($"Couldn't locate {path} on its drive to check that it is separate from other synced folders and the app's saved data: {exception.Message}", exception);
        }
    }

    /// <summary>Whether a registered root's directory, where it lies now, is, holds or lies inside <paramref name="placement"/>.</summary>
    private static bool PlacedOverlap(string existingPath, PhysicalPlacement? placement) =>
        placement is not null && Place(existingPath) is { } existing && existing.Overlaps(placement);

    /// <summary>Compares paths element by element, so /data and /database do not count as nested.</summary>
    private static bool Overlaps(string first, string second)
    {
        return Contains(first, second) || Contains(second, first);

        static bool Contains(string outer, string inner) =>
            inner == outer || inner.StartsWith(outer.EndsWith('/') ? outer : outer + "/", StringComparison.Ordinal);
    }

    private static string NewEpoch() => Guid.NewGuid().ToString("N");

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
