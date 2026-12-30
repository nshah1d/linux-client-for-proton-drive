using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>
/// Answers whether the engine's local adapter holds an object, of a name in a directory or of an identity, from the
/// engine's own store, read only. The store holds every local object the engine has committed, each under the identity the
/// client gave it, so what it holds nothing of by either route is something the engine has not committed to knowing,
/// whatever any clock says.
/// </summary>
/// <remarks>
/// <para>
/// Names are compared without regard to case, as the engine compares a directory's children, so a name differing only in
/// case from one the engine holds counts as held. A store that cannot be read, or holds no such table, answers nothing,
/// and the watcher then keeps to what it can prove itself.
/// </para>
/// <para>
/// This connection sees only what the store has committed, and the adapter holds a transaction open between its units, so
/// a change made since the last commit is not seen here. A file with one name that was renamed since then is still held by
/// its identity.
/// </para>
/// </remarks>
internal sealed class EngineKnownNames(string localStorePath, int volumeId)
{
    private readonly object _gate = new();

    public bool? Holds(long directoryIdentity, string name) => Read(command =>
    {
        command.CommandText =
            "SELECT child.Name FROM AdapterTree AS parent JOIN AdapterTree AS child ON child.ParentId = parent.Id " +
            "WHERE parent.VolumeId = $volume AND parent.AltId = $directory";
        command.Parameters.AddWithValue("$directory", directoryIdentity);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(0), name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    });

    /// <summary>Whether the store holds an object of this identity, under whatever name and in whatever directory.</summary>
    public bool? HoldsObject(long identity) => Read(command =>
    {
        command.CommandText = "SELECT 1 FROM AdapterTree WHERE VolumeId = $volume AND AltId = $identity LIMIT 1";
        command.Parameters.AddWithValue("$identity", identity);
        return command.ExecuteScalar() is not null;
    });

    private bool? Read(Func<SqliteCommand, bool> question)
    {
        lock (_gate)
        {
            try
            {
                using var connection = new SqliteConnection(SqliteConnections.For(localStorePath, SqliteOpenMode.ReadOnly));
                connection.Open();
                using var command = connection.CreateCommand();
                command.Parameters.AddWithValue("$volume", volumeId);
                return question(command);
            }
            catch (SqliteException)
            {
                return null;
            }
        }
    }
}
