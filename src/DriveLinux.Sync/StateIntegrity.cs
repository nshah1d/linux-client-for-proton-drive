using Microsoft.Data.Sqlite;

namespace DriveLinux.Sync;

/// <summary>What a check of one SQLite store found.</summary>
public enum StoreCondition
{
    /// <summary>No file exists.</summary>
    Absent,

    /// <summary>The store opens and its quick check reports nothing wrong.</summary>
    Sound,

    /// <summary>The file is not a database, or the database reports corruption.</summary>
    Damaged,

    /// <summary>The store could not be read for another reason, such as permissions, so its condition is unknown.</summary>
    Unreadable,
}

/// <summary>A store of recovery truth that is damaged or unreadable, which nothing may repair or replace automatically.</summary>
public sealed class StateDamagedException : Exception
{
    public StateDamagedException()
    {
    }

    public StateDamagedException(string message)
        : base(message)
    {
    }

    public StateDamagedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public StateDamagedException(string store, StoreCondition condition)
        : base($"The saved sync data in {store} is {condition.ToString().ToLowerInvariant()}. It was kept in place for recovery")
    {
        Store = store;
        Condition = condition;
    }

    public string? Store { get; }

    public StoreCondition Condition { get; }
}

/// <summary>Checks SQLite stores before they are used, so damage is found before anything reads it as truth.</summary>
public static class StateIntegrity
{
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    /// <summary>
    /// Opens a store and runs SQLite's quick check. The store is opened for writing, as its owner will open it, so a
    /// write-ahead log left by a crash is recovered exactly as the owner would recover it.
    /// </summary>
    public static StoreCondition Check(string path)
    {
        if (!File.Exists(path))
        {
            return StoreCondition.Absent;
        }

        try
        {
            using var connection = new SqliteConnection(SqliteConnections.For(path, SqliteOpenMode.ReadWrite));
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check";
            return command.ExecuteScalar() as string == "ok" ? StoreCondition.Sound : StoreCondition.Damaged;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase)
        {
            return StoreCondition.Damaged;
        }
        catch (SqliteException)
        {
            return StoreCondition.Unreadable;
        }
    }

    /// <summary>Refuses to continue unless a store of recovery truth is absent or sound.</summary>
    public static void RequireSoundOrAbsent(string path)
    {
        var condition = Check(path);
        if (condition is StoreCondition.Damaged or StoreCondition.Unreadable)
        {
            throw new StateDamagedException(path, condition);
        }
    }
}
