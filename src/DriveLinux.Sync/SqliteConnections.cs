using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>
/// Connection strings for the client's own databases, built by the provider's builder rather than formatted, so a path
/// holding a separator, a quote or an option name stays one path and never sets another option of the connection.
/// </summary>
public static class SqliteConnections
{
    /// <summary>A connection to the database at <paramref name="path"/>, unpooled, opened as <paramref name="mode"/> asks.</summary>
    public static string For(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate) =>
        new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString();
}
