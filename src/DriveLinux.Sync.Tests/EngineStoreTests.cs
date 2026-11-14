using Microsoft.Data.Sqlite;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The engine's three databases are in write-ahead logging once it has run, so a commit writes each changed page once
/// rather than to a rollback journal and again to the database, and they hold what the engine committed across a restart.
/// </summary>
public sealed class EngineStoreTests
{
    [Fact]
    public async Task EngineStoresUseTheWriteAheadLogAndKeepWhatTheEngineCommitted()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a.txt", Content("a", 1));
        world.WriteLocal("b/c.txt", Content("c", 1));
        Assert.True((await world.SyncAsync()).Quiescent);
        await world.RestartHostAsync();
        Assert.True((await world.SyncAsync()).Quiescent);

        foreach (var store in new[] { "RemoteAdapter.sqlite", "LocalAdapter.sqlite", "SyncEngine.sqlite" })
        {
            using var connection = new SqliteConnection($"Data Source={Path.Combine(world.StateDirectory, store)};Mode=ReadOnly;Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode";
            Assert.Equal("wal", command.ExecuteScalar() as string);
        }

        world.AssertConverged();
        Assert.Equal(2, world.RemoteSnapshot().Count(entry => entry.Value != "dir"));
    }
}
