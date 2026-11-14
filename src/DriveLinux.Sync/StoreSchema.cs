using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>A store written by a newer build than this one, refused with nothing in it changed.</summary>
public sealed class StoreFromNewerBuildException : Exception
{
    public StoreFromNewerBuildException()
    {
    }

    public StoreFromNewerBuildException(string message)
        : base(message)
    {
    }

    public StoreFromNewerBuildException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public StoreFromNewerBuildException(string store, int found, int known)
        : base($"The saved data in {store} uses version {found}. This app supports up to version {known}. The data was kept unchanged. Use a compatible app version")
    {
        Store = store;
    }

    public string? Store { get; }
}

/// <summary>
/// The schema version of each of the client's own SQLite stores, kept in SQLite's user version. A store is read for its
/// version before anything else opens it, so one written by a newer build is refused before any statement could change
/// it; a store at an older version is brought forward by its owner's migrations and then stamped with the current one.
/// </summary>
/// <remarks>
/// A store from before versions were kept reads as version 0, and its owner's additive migrations, each applied only
/// where the column or table is missing, bring it to version 1.
/// </remarks>
public static class StoreSchema
{
    /// <summary>Reads a store's version, refusing a store newer than <paramref name="known"/>; an absent store reads as 0.</summary>
    /// <exception cref="StoreFromNewerBuildException">The store was written by a newer build.</exception>
    public static int RefuseNewer(string path, int known)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        int found;
        using (var connection = new SqliteConnection(SqliteConnections.For(path, SqliteOpenMode.ReadWrite)))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            found = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return found > known ? throw new StoreFromNewerBuildException(path, found, known) : found;
    }

    /// <summary>Records the version the store's owner has brought it to.</summary>
    public static void Stamp(SqliteConnection connection, int version)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA user_version = {version.ToString(CultureInfo.InvariantCulture)}";
        command.ExecuteNonQuery();
    }
}
