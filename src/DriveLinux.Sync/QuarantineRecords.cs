using System.Globalization;

namespace DriveLinux.Sync;

/// <summary>Where each root's damaged or foreign state was kept aside, and why.</summary>
/// <remarks>Kept in the operation journal's database, on its connection and under its lock.</remarks>
public sealed class QuarantineRecords
{
    private readonly OperationJournal _journal;

    internal QuarantineRecords(OperationJournal journal)
    {
        _journal = journal;
    }

    public void Record(int rootId, string reason, string keptAt, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "INSERT INTO quarantines (root_id, reason, kept_at, recorded_at) VALUES ($root, $reason, $kept, $at)";
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$reason", reason);
            command.Parameters.AddWithValue("$kept", keptAt);
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<QuarantineRecord> OfRoot(int rootId)
    {
        lock (_journal.Gate)
        {
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = "SELECT root_id, reason, kept_at, recorded_at FROM quarantines WHERE root_id = $root ORDER BY id";
            command.Parameters.AddWithValue("$root", rootId);
            using var reader = command.ExecuteReader();
            var records = new List<QuarantineRecord>();
            while (reader.Read())
            {
                records.Add(new QuarantineRecord(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture)));
            }

            return records;
        }
    }
}
