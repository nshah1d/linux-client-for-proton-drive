using Microsoft.Data.Sqlite;
using Proton.Drive.Sdk.Sync.DataAccess;
using Proton.Drive.Sdk.Sync.DataAccess.Databases;

namespace DriveLinux.Sync;

/// <summary>How a root's engine stores compare with the stores this build's engine creates.</summary>
public enum EngineSchemaMatch
{
    /// <summary>Every table and column is the same.</summary>
    Same,

    /// <summary>The stores lack tables or columns this engine creates and nothing more: an older engine wrote them.</summary>
    Older,

    /// <summary>The stores hold a table or column this engine does not create: a newer or another engine wrote them.</summary>
    Other,
}

/// <summary>
/// The shape of the engine's three stores, compared table by table and column by column with the shape this build's
/// engine gives a new set, so a root's state is never opened by an engine that does not know everything in it.
/// </summary>
/// <remarks>
/// <para>
/// Proton's engine keeps no schema version. It creates its tables if they are missing and adds the columns it has gained
/// to a table that lacks them, so stores an older engine wrote are brought forward by the engine itself when it opens
/// them, as Proton's own clients upgrade. Stores holding anything this engine would not create were written by a newer
/// or another engine; this engine would read them without what it does not know, so they are kept aside and the root is
/// adopted afresh, which pairs every identical file and duplicates or deletes nothing.
/// </para>
/// <para>
/// The new set is made in a scratch directory once per process and read the same way as a root's stores, so the
/// comparison holds for whatever engine the build carries.
/// </para>
/// </remarks>
public static class EngineSchema
{
    /// <summary>The engine's stores in a root's state directory, in the order the engine host opens them.</summary>
    public static readonly string[] Stores = ["RemoteAdapter.sqlite", "LocalAdapter.sqlite", "SyncEngine.sqlite"];

    /// <summary>Compares the stores in a state directory with a new set's shape.</summary>
    public static EngineSchemaMatch Compare(string directory, IReadOnlyList<IReadOnlySet<string>> fresh)
    {
        var match = EngineSchemaMatch.Same;
        for (var store = 0; store < Stores.Length; store++)
        {
            var stored = Read(Path.Combine(directory, Stores[store]));
            if (!stored.IsSubsetOf(fresh[store]))
            {
                return EngineSchemaMatch.Other;
            }

            if (stored.Count < fresh[store].Count)
            {
                match = EngineSchemaMatch.Older;
            }
        }

        return match;
    }

    /// <summary>The shape of a new set of the engine's stores, made by the engine's own databases in a scratch directory that is then removed.</summary>
    public static IReadOnlyList<IReadOnlySet<string>> Fresh(string scratch)
    {
        if (Directory.Exists(scratch))
        {
            Directory.Delete(scratch, recursive: true);
        }

        Directory.CreateDirectory(scratch);
        try
        {
            Database[] databases =
            [
                new RemoteAdapterDatabase(new DatabaseConfig(Path.Combine(scratch, Stores[0]))),
                new LocalAdapterDatabase(new DatabaseConfig(Path.Combine(scratch, Stores[1]))),
                new SyncEngineDatabase(new DatabaseConfig(Path.Combine(scratch, Stores[2]))),
            ];
            foreach (var database in databases)
            {
                database.Open();
                database.Close();
            }

            return [.. Stores.Select(store => (IReadOnlySet<string>)Read(Path.Combine(scratch, store)))];
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>Every column of every table of one store, each as its table, name, type, nullability and key position.</summary>
    internal static HashSet<string> Read(string path)
    {
        var columns = new HashSet<string>(StringComparer.Ordinal);
        using var connection = new SqliteConnection(SqliteConnections.For(path, SqliteOpenMode.ReadWrite));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.name, c.name, c.type, c."notnull", c.pk
            FROM sqlite_master AS m, pragma_table_info(m.name) AS c
            WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite_%'
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            columns.Add($"{reader.GetString(0)}.{reader.GetString(1)} {reader.GetString(2)} notnull={reader.GetInt64(3)} pk={reader.GetInt64(4)}");
        }

        return columns;
    }
}
