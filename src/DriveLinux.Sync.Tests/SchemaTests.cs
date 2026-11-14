using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Every store of the client's own carries a schema version, a store a newer build wrote is refused
/// with nothing in it changed, an older one is brought forward, and engine stores this engine does not fully know are
/// kept aside while the root is adopted afresh.
/// </summary>
public sealed class SchemaTests : IDisposable
{
    private readonly string _container = Directory.CreateTempSubdirectory("schema-").FullName;

    public void Dispose() => Directory.Delete(_container, recursive: true);

    /// <summary>A registry a newer build wrote is refused, and not one byte of it changes.</summary>
    [Fact]
    public void ANewerRegistryIsRefusedUnchanged()
    {
        var path = Path.Combine(_container, "registry.sqlite");
        new RootRegistry(path).Dispose();
        SetVersion(path, RootRegistry.SchemaVersion + 1);
        var before = Digest(path);

        var refusal = Assert.Throws<StoreFromNewerBuildException>(() => new RootRegistry(path));

        Assert.Equal(path, refusal.Store);
        Assert.Equal(before, Digest(path));
    }

    /// <summary>A journal a newer build wrote is refused, and not one byte of it changes.</summary>
    [Fact]
    public void ANewerJournalIsRefusedUnchanged()
    {
        var path = Path.Combine(_container, "journal.sqlite");
        new OperationJournal(path).Dispose();
        SetVersion(path, OperationJournal.SchemaVersion + 1);
        var before = Digest(path);

        Assert.Throws<StoreFromNewerBuildException>(() => new OperationJournal(path));

        Assert.Equal(before, Digest(path));
    }

    /// <summary>A baseline store a newer build wrote is refused, and not one byte of it changes.</summary>
    [Fact]
    public void ANewerBaselineStoreIsRefusedUnchanged()
    {
        var path = Path.Combine(_container, "ContentBaselines.sqlite");
        new SqliteContentBaselines(path).Dispose();
        SetVersion(path, SqliteContentBaselines.SchemaVersion + 1);
        var before = Digest(path);

        Assert.Throws<StoreFromNewerBuildException>(() => new SqliteContentBaselines(path));

        Assert.Equal(before, Digest(path));
    }

    /// <summary>A store from before versions were kept opens with what it holds and is stamped with the current version.</summary>
    [Fact]
    public void AStoreFromBeforeVersionsOpensAndIsStamped()
    {
        var path = Path.Combine(_container, "registry.sqlite");
        using (var registry = new RootRegistry(path))
        {
            registry.SetBandwidthLimits(BandwidthLimits.Floor, 0);
        }

        SetVersion(path, 0);

        using (var registry = new RootRegistry(path))
        {
            Assert.Equal((BandwidthLimits.Floor, 0L), registry.BandwidthLimits());
        }

        Assert.Equal(RootRegistry.SchemaVersion, Version(path));
    }

    /// <summary>A new set of engine stores matches itself, one missing a table is older, and one with a column more is another engine's.</summary>
    [Fact]
    public void EngineStoresAreComparedByTheirTablesAndColumns()
    {
        var fresh = EngineSchema.Fresh(Path.Combine(_container, "probe"));
        var stores = Path.Combine(_container, "stores");
        MakeStores(stores);
        Assert.Equal(EngineSchemaMatch.Same, EngineSchema.Compare(stores, fresh));

        Execute(Path.Combine(stores, "SyncEngine.sqlite"), "ALTER TABLE SyncedTree ADD COLUMN Unknown INTEGER");
        Assert.Equal(EngineSchemaMatch.Other, EngineSchema.Compare(stores, fresh));

        MakeStores(stores);
        Execute(Path.Combine(stores, "LocalAdapter.sqlite"), "DROP TABLE DetectedUpdates");
        Assert.Equal(EngineSchemaMatch.Older, EngineSchema.Compare(stores, fresh));
        Assert.False(Directory.Exists(Path.Combine(_container, "probe")));
    }

    /// <summary>
    /// A root whose engine stores another engine wrote is not opened over them: its state is kept aside whole, the root
    /// is adopted afresh, and nothing is uploaded, downloaded or deleted.
    /// </summary>
    [Fact]
    public async Task EngineStoresAnotherEngineWroteAreKeptAsideAndTheRootAdopted()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("r", "a.txt", "a"u8.ToArray());
        world.Write("r", "dir/b.txt", "b"u8.ToArray());
        var root = await world.RegisterThroughDriverAsync("r", _ => { });
        await SettleAsync(world);
        world.RemoteEffects(root);
        await world.StopDriverAsync();

        Execute(Path.Combine(world.StateDirectory, "roots", root.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "SyncEngine.sqlite"), "ALTER TABLE SyncedTree ADD COLUMN Unknown INTEGER");
        await world.StartFromStateAsync(world.StateDirectory);
        var status = await SettleAsync(world);

        var quarantine = Assert.Single(world.Driver!.Journal.Quarantines.OfRoot(root.Id));
        Assert.Contains("written by a newer or different sync component", quarantine.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "delete" or "trash");
        Assert.Equal(["a.txt", "dir", "dir/b.txt"], world.LocalSnapshot("r").Keys);
        Assert.Equal(RootState.UpToDate, status.State);
    }

    /// <summary>
    /// A root whose engine state was written under an earlier naming is read whole from Proton at its next start,
    /// so a name that changed with no change sent by Proton reaches the local file; the naming is then recorded, and a
    /// later start reads nothing whole for it.
    /// </summary>
    [Fact]
    public async Task ARootWrittenUnderAnEarlierNamingIsReadWholeAtItsNextStart()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("r", "doc", []);
        var root = await world.RegisterThroughDriverAsync("r", _ => { });
        await SettleAsync(world);
        Assert.Equal(SyncDriver.Naming, world.Registry.Naming(root.Id));
        await world.StopDriverAsync();

        var tree = world.RemoteTree(root);
        var node = tree.FindPath(tree.Root, "doc")!;
        tree.Move(node, node.Parent!, "doc.protondoc");
        using (var registry = new RootRegistry(Path.Combine(world.StateDirectory, "registry.sqlite")))
        {
            registry.SetNaming(root.Id, 0);
        }

        await world.StartFromStateAsync(world.StateDirectory);
        var status = await SettleAsync(world);

        Assert.Equal(RootState.UpToDate, status.State);
        Assert.Equal(["doc.protondoc"], world.LocalSnapshot("r").Keys);
        Assert.Empty(world.Driver!.LocalClient(root.Id).Recoveries.Entries());
        Assert.Equal(SyncDriver.Naming, world.Registry.Naming(root.Id));
        var requested = world.Events(root).WholeReadsRequested;
        await world.RestartDriverAsync();
        await SettleAsync(world);
        Assert.Equal(requested, world.Events(root).WholeReadsRequested);
    }

    private static async Task<RootStatus> SettleAsync(DriverWorld world)
    {
        RootStatus? status = null;
        for (var pass = 0; pass < 6 && status?.State != RootState.UpToDate; pass++)
        {
            status = Assert.Single(await world.PassAsync());
        }

        return status!;
    }

    private static void MakeStores(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }

        Directory.CreateDirectory(directory);
        CopyFresh(directory);
    }

    /// <summary>Fills a directory with a new set of the engine's stores, made the way the engine host makes them.</summary>
    private static void CopyFresh(string directory)
    {
        Proton.Drive.Sdk.Sync.DataAccess.Database[] databases =
        [
            new Proton.Drive.Sdk.Sync.DataAccess.Databases.RemoteAdapterDatabase(new Proton.Drive.Sdk.Sync.DataAccess.DatabaseConfig(Path.Combine(directory, EngineSchema.Stores[0]))),
            new Proton.Drive.Sdk.Sync.DataAccess.Databases.LocalAdapterDatabase(new Proton.Drive.Sdk.Sync.DataAccess.DatabaseConfig(Path.Combine(directory, EngineSchema.Stores[1]))),
            new Proton.Drive.Sdk.Sync.DataAccess.Databases.SyncEngineDatabase(new Proton.Drive.Sdk.Sync.DataAccess.DatabaseConfig(Path.Combine(directory, EngineSchema.Stores[2]))),
        ];
        foreach (var database in databases)
        {
            database.Open();
            database.Close();
        }
    }

    private static void SetVersion(string path, int version) => Execute(path, $"PRAGMA user_version = {version}");

    private static int Version(string path)
    {
        using var connection = new SqliteConnection(SqliteConnections.For(path, SqliteOpenMode.ReadOnly));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Execute(string path, string sql)
    {
        using var connection = new SqliteConnection(SqliteConnections.For(path, SqliteOpenMode.ReadWrite));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>The bytes of a store and of any write-ahead log beside it, so a change anywhere shows.</summary>
    private static string Digest(string path)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in new[] { path, path + "-wal" }.Where(File.Exists))
        {
            hash.AppendData(File.ReadAllBytes(file));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
