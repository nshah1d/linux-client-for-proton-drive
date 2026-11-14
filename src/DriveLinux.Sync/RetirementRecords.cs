using System.Globalization;

namespace DriveLinux.Sync;

/// <summary>
/// For each local file retired by a confirmed web deletion, the copy in Proton's Trash proved to hold the same bytes.
/// </summary>
/// <remarks>Kept in the operation journal's database, on its connection and under its lock.</remarks>
public sealed class RetirementRecords
{
    private readonly OperationJournal _journal;

    internal RetirementRecords(OperationJournal journal)
    {
        _journal = journal;
    }

    /// <summary>
    /// Records that a local file retired by a confirmed web deletion has a copy in Proton's Trash with the same bytes,
    /// which is what lets its recovery entry be reclaimed later. A later record for the same local object replaces it.
    /// </summary>
    public void Record(int rootId, long localIdentity, string localSha1, string remoteId, string remoteSha1, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = """
                INSERT INTO retirements (root_id, local_identity, local_sha1, remote_id, remote_sha1, recorded_at)
                VALUES ($root, $local, $localSha1, $remote, $remoteSha1, $at)
                ON CONFLICT (root_id, local_identity) DO UPDATE SET local_sha1 = excluded.local_sha1, remote_id = excluded.remote_id,
                    remote_sha1 = excluded.remote_sha1, recorded_at = excluded.recorded_at
                """;
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$local", localIdentity);
            command.Parameters.AddWithValue("$localSha1", localSha1);
            command.Parameters.AddWithValue("$remote", remoteId);
            command.Parameters.AddWithValue("$remoteSha1", remoteSha1);
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Forgets the retirements of local objects whose recovery entry is gone, since nothing is left for them to let
    /// reclaim, and a later object given the same identity must not inherit them.
    /// </summary>
    public void Forget(int rootId, IEnumerable<long> localIdentities)
    {
        lock (_journal.Gate)
        {
            using var transaction = _journal.Connection.BeginTransaction();
            using var command = _journal.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM retirements WHERE root_id = $root AND local_identity = $local";
            command.Parameters.AddWithValue("$root", rootId);
            var local = command.Parameters.AddWithValue("$local", 0L);
            foreach (var identity in localIdentities)
            {
                local.Value = identity;
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>The remote copy a retired local object was proved to have when it retired, or null when none was recorded.</summary>
    public (string LocalSha1, string RemoteId, string RemoteSha1)? Find(int rootId, long localIdentity)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "SELECT local_sha1, remote_id, remote_sha1 FROM retirements WHERE root_id = $root AND local_identity = $local";
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$local", localIdentity);
            using var reader = command.ExecuteReader();
            return reader.Read() ? (reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
        }
    }
}
