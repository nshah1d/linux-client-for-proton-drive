using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>
/// Every request admitted through the control socket: its idempotency key, the digest and canonical form of its
/// arguments, the generation it moved its root to, and where it stands.
/// </summary>
/// <remarks>Kept in the operation journal's database, on its connection and under its lock.</remarks>
public sealed class AdmittedOperations
{
    /// <summary>The most operations waiting to be carried out at once, so a caller cannot queue work without end.</summary>
    internal const int MostOpen = 1024;

    /// <summary>
    /// The kinds carried out as they are admitted, which leave nothing waiting and so do not count against <see cref="MostOpen"/>.
    /// They include what undoes a full queue, a resume that lets blocked work run and a cancel that ends it, and a sign-out,
    /// which has to be heard whatever is waiting.
    /// </summary>
    private static readonly HashSet<string> CarriedOutAsAdmitted = new(StringComparer.Ordinal) { "pause", "resume", "cancel", "export_recovery", "discard_recovery", "resolve_conflict", "sign_out" };

    /// <summary>
    /// The longest arguments kept once an operation has settled. A settled operation is never applied again and its digest
    /// still answers a repeat of its key, so what a settled record costs does not follow what a caller sent.
    /// </summary>
    internal const int LongestSettledPayload = 4096;

    /// <summary>The longest idempotency key or caller label admitted. Both are kept for as long as the operation is.</summary>
    internal const int LongestLabel = 256;

    /// <summary>The longest result kept, in characters. A failure can repeat what its request named, a path among it.</summary>
    internal const int LongestResult = 16 * 1024;

    private const string OpenStates = $"('{nameof(OperationState.Accepted)}', '{nameof(OperationState.Running)}', '{nameof(OperationState.Blocked)}')";

    private readonly OperationJournal _journal;

    internal AdmittedOperations(OperationJournal journal)
    {
        _journal = journal;
    }

    /// <summary>
    /// Admits a request durably, in one transaction with its idempotency key and payload digest. The same key with the
    /// same kind, root and digest returns the operation already admitted; the same key for anything else is refused.
    /// A caller that names the generation it expects is refused when the root has moved past it. A new admission moves
    /// the root to its next generation.
    /// </summary>
    /// <exception cref="AdmissionRefusedException">
    /// The key belongs to a different request, the key or caller label is too long, a kind that waits to be carried out
    /// finds <see cref="MostOpen"/> operations already waiting, or the generation is stale.
    /// </exception>
    /// <param name="kind">The operation's kind, as a caller names it.</param>
    /// <param name="rootId">The root the operation is for, or the service's own scope.</param>
    /// <param name="idempotencyKey">The key the request is admitted under once.</param>
    /// <param name="payload">The request's arguments in canonical form, kept so an admitted operation can be applied after a restart.</param>
    /// <param name="caller">The label of whoever asked, kept with the operation, or null.</param>
    /// <param name="expectedGeneration">The root's generation the caller expects, or null to admit at any.</param>
    /// <param name="at">When the request is admitted, recorded as the operation's admission and its last change.</param>
    public Admission Admit(string kind, int rootId, string idempotencyKey, string payload, string? caller, long? expectedGeneration, DateTimeOffset at)
    {
        var payloadDigest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{kind}\n{rootId}\n{payload}")));
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var transaction = _journal.Connection.BeginTransaction();
            if (FindByKey(idempotencyKey, transaction) is { } existing)
            {
                if (existing.Kind != kind || existing.RootId != rootId || existing.PayloadDigest != payloadDigest)
                {
                    throw new AdmissionRefusedException("idempotency_conflict", "This idempotency key was already used for a different request. Use a new key");
                }

                return new Admission(existing, IsNew: false);
            }

            // After the look for the key: an operation an earlier build admitted under a longer one can still be followed.
            if (idempotencyKey.Length > LongestLabel || caller?.Length > LongestLabel)
            {
                throw new AdmissionRefusedException("invalid_arguments", $"An idempotency key and a caller label can each contain up to {LongestLabel} characters");
            }

            if (!CarriedOutAsAdmitted.Contains(kind))
            {
                using var open = _journal.Connection.CreateCommand();
                open.Transaction = transaction;
                open.CommandText = $"SELECT COUNT(*) FROM operations WHERE state IN {OpenStates}";
                if (Convert.ToInt64(open.ExecuteScalar(), CultureInfo.InvariantCulture) >= MostOpen)
                {
                    throw new AdmissionRefusedException("too_many_open", $"There are already {MostOpen} requests waiting. Try again when some have finished");
                }
            }

            var generation = GenerationOf(rootId, transaction);
            if (expectedGeneration is { } expected && expected != generation)
            {
                throw new AdmissionRefusedException("stale_generation", $"The synced folder changed to version {generation}; this request used version {expected}. Read its status again before continuing");
            }

            var record = new OperationRecord(Guid.NewGuid().ToString("N"), kind, rootId, idempotencyKey, payloadDigest, caller, generation + 1, OperationState.Accepted, null, at, at);
            using (var insert = _journal.Connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO operations (operation_id, kind, root_id, idempotency_key, payload_digest, payload, caller, generation, state, admitted_at, updated_at)
                    VALUES ($id, $kind, $root, $key, $digest, $payload, $caller, $generation, $state, $at, $at)
                    """;
                insert.Parameters.AddWithValue("$payload", payload);
                insert.Parameters.AddWithValue("$id", record.OperationId);
                insert.Parameters.AddWithValue("$kind", kind);
                insert.Parameters.AddWithValue("$root", rootId);
                insert.Parameters.AddWithValue("$key", idempotencyKey);
                insert.Parameters.AddWithValue("$digest", payloadDigest);
                insert.Parameters.AddWithValue("$caller", (object?)caller ?? DBNull.Value);
                insert.Parameters.AddWithValue("$generation", record.Generation);
                insert.Parameters.AddWithValue("$state", OperationState.Accepted.ToString());
                insert.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
                insert.ExecuteNonQuery();
            }

            using (var advance = _journal.Connection.CreateCommand())
            {
                advance.Transaction = transaction;
                advance.CommandText = "INSERT INTO root_generations (root_id, generation) VALUES ($root, $generation) ON CONFLICT (root_id) DO UPDATE SET generation = excluded.generation";
                advance.Parameters.AddWithValue("$root", rootId);
                advance.Parameters.AddWithValue("$generation", record.Generation);
                advance.ExecuteNonQuery();
            }

            transaction.Commit();
            return new Admission(record, IsNew: true);
        }
    }

    /// <summary>The canonical arguments an operation was admitted with.</summary>
    public string? Payload(string operationId)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "SELECT payload FROM operations WHERE operation_id = $id";
            command.Parameters.AddWithValue("$id", operationId);
            return command.ExecuteScalar() as string;
        }
    }

    /// <summary>The operation generation a root has reached; zero before its first admitted operation.</summary>
    public long Generation(int rootId)
    {
        lock (_journal.Gate)
        {
            return GenerationOf(rootId, transaction: null);
        }
    }

    /// <summary>Moves an operation to a new state with its result, keeping its identity and admission.</summary>
    public void SetState(string operationId, OperationState state, string? result, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = $"UPDATE operations SET state = $state, result = COALESCE(substr($result, 1, {LongestResult}), result), updated_at = $at, payload = CASE WHEN $state NOT IN {OpenStates} AND length(payload) > {LongestSettledPayload} THEN '' ELSE payload END WHERE operation_id = $id";
            command.Parameters.AddWithValue("$state", state.ToString());
            command.Parameters.AddWithValue("$result", (object?)result ?? DBNull.Value);
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$id", operationId);
            command.ExecuteNonQuery();
        }
    }

    public OperationRecord? Find(string operationId)
    {
        lock (_journal.Gate)
        {
            return QueryOperations("WHERE operation_id = $value", operationId).SingleOrDefault();
        }
    }

    /// <summary>The operation admitted under an idempotency key, or null when no request has used it.</summary>
    public OperationRecord? ByKey(string idempotencyKey)
    {
        lock (_journal.Gate)
        {
            return QueryOperations("WHERE idempotency_key = $value", idempotencyKey).SingleOrDefault();
        }
    }

    /// <summary>Deletes up to a batch of the settled operations recorded at or before a row, and returns how many.</summary>
    internal int DeleteSettledThrough(long cut, int batch)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = $"DELETE FROM operations WHERE rowid IN (SELECT rowid FROM operations WHERE rowid <= $cut AND state NOT IN {OpenStates} LIMIT $batch)";
            command.Parameters.AddWithValue("$cut", cut);
            command.Parameters.AddWithValue("$batch", batch);
            return command.ExecuteNonQuery();
        }
    }

    /// <summary>Operations not yet completed, cancelled or failed, oldest first.</summary>
    public IReadOnlyList<OperationRecord> Open()
    {
        lock (_journal.Gate)
        {
            return QueryOperations($"WHERE state IN ('{OperationState.Accepted}', '{OperationState.Running}', '{OperationState.Blocked}') ORDER BY admitted_at, operation_id", value: null);
        }
    }

    /// <summary>Every operation for a root, newest first.</summary>
    public IReadOnlyList<OperationRecord> OfRoot(int rootId)
    {
        lock (_journal.Gate)
        {
            return QueryOperations("WHERE root_id = $value ORDER BY generation DESC", rootId);
        }
    }

    private OperationRecord? FindByKey(string key, SqliteTransaction transaction)
    {
        using var command = _journal.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = OperationColumns + " WHERE idempotency_key = $key";
        command.Parameters.AddWithValue("$key", key);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadOperation(reader) : null;
    }

    private long GenerationOf(int rootId, SqliteTransaction? transaction)
    {
        using var command = _journal.Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT generation FROM root_generations WHERE root_id = $root";
        command.Parameters.AddWithValue("$root", rootId);
        return command.ExecuteScalar() is long generation ? generation : 0;
    }

    private const string OperationColumns = "SELECT operation_id, kind, root_id, idempotency_key, payload_digest, caller, generation, state, result, admitted_at, updated_at FROM operations";

    private List<OperationRecord> QueryOperations(string where, object? value)
    {
        using var command = _journal.Connection.CreateCommand();
        command.CommandText = $"{OperationColumns} {where}";
        if (value is not null)
        {
            command.Parameters.AddWithValue("$value", value);
        }

        using var reader = command.ExecuteReader();
        var records = new List<OperationRecord>();
        while (reader.Read())
        {
            records.Add(ReadOperation(reader));
        }

        return records;
    }

    private static OperationRecord ReadOperation(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetInt32(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetInt64(6),
        Enum.Parse<OperationState>(reader.GetString(7)),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture),
        DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture));
}
