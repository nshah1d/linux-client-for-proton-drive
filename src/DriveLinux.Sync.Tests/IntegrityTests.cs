using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Damaged stores, state from another mapping, an older copy of the state and a
/// rebinding to other storage. Damaged engine state is never read as an empty baseline, recovery truth is never
/// replaced, and no route removes anything on either side.
/// </summary>
public sealed class IntegrityTests
{
    /// <summary>
    /// A state directory whose path holds what reads as connection options opens its stores at exactly that path, written
    /// to, rather than taking any part of the path as an option of the connection.
    /// </summary>
    [Fact]
    public void AStatePathIsNeverReadAsConnectionOptions()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"pdl-{Guid.NewGuid():N}", "state;Mode=ReadOnly;Cache=Shared");
        Directory.CreateDirectory(directory);
        try
        {
            using (var registry = new RootRegistry(Path.Combine(directory, "registry.sqlite")))
            {
                Assert.Empty(registry.Roots());
            }

            Assert.True(File.Exists(Path.Combine(directory, "registry.sqlite")));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(directory)!, recursive: true);
        }
    }

    /// <summary>A damaged engine store is quarantined and the root adopted afresh, removing nothing.</summary>
    [Fact]
    public async Task DamagedEngineStoreIsQuarantinedAndTheRootAdoptedAfresh()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("b/c.txt", Content("c", 1)));
        await world.StopDriverAsync();

        Damage(Path.Combine(world.StateDirectory, "roots", "1", "LocalAdapter.sqlite"));
        world.Write("r", "while-stopped.txt", Content("while", 1));
        await world.StartFromStateAsync(world.StateDirectory);
        await SettleAsync(world);

        AssertSettled(world, root);
        var quarantine = Assert.Single(world.Driver!.Journal.Quarantines.OfRoot(root.Id));
        Assert.Contains("LocalAdapter.sqlite", quarantine.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(quarantine.KeptAt, "LocalAdapter.sqlite")));
        Assert.Equal(("create-file", "while-stopped.txt"), Assert.Single(world.RemoteEffects(root)));
    }

    [Fact]
    public async Task DamagedBaselineStoreIsSetAsideWithoutRebuildingTheRoot()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)));
        await world.StopDriverAsync();

        Damage(Path.Combine(world.StateDirectory, "roots", "1", "ContentBaselines.sqlite"));
        await world.StartFromStateAsync(world.StateDirectory);
        await SettleAsync(world);

        Assert.Contains("ContentBaselines.sqlite", Assert.Single(world.Driver!.Journal.Quarantines.OfRoot(root.Id)).Reason, StringComparison.Ordinal);
        Assert.Empty(world.RemoteEffects(root));
        world.Write("r", "a.txt", Content("a", 2, 3000));
        await SettleAsync(world);
        Assert.Equal(("write-revision", "a.txt"), Assert.Single(world.RemoteEffects(root)));
        AssertSettled(world, root);
    }

    [Fact]
    public async Task DamagedJournalStopsTheServiceAndStaysAsItWas()
    {
        await using var world = new DriverWorld();
        await SyncedAsync(world, ("a.txt", Content("a", 1)));
        await world.StopDriverAsync();
        var journal = Path.Combine(world.StateDirectory, "journal.sqlite");
        Damage(journal);
        var damaged = await File.ReadAllBytesAsync(journal, Cancel);

        var refusal = await Assert.ThrowsAsync<StateDamagedException>(() => world.StartFromStateAsync(world.StateDirectory));

        Assert.Equal(journal, refusal.Store);
        Assert.Equal(damaged, await File.ReadAllBytesAsync(journal, Cancel));
    }

    [Fact]
    public async Task DamagedRegistryRefusesToOpenAndStaysAsItWas()
    {
        await using var world = new DriverWorld();
        await SyncedAsync(world, ("a.txt", Content("a", 1)));
        await world.StopDriverAsync();
        var registry = Path.Combine(world.StateDirectory, "registry.sqlite");
        Damage(registry);
        var damaged = await File.ReadAllBytesAsync(registry, Cancel);

        var refusal = Assert.Throws<StateDamagedException>(() => new RootRegistry(registry));

        Assert.Equal(registry, refusal.Store);
        Assert.Equal(damaged, await File.ReadAllBytesAsync(registry, Cancel));
    }

    /// <summary>State carrying another mapping's epoch never drives the root.</summary>
    [Fact]
    public async Task StateFromAnotherMappingIsQuarantinedNotUsed()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("b.txt", Content("b", 1)));
        await world.StopDriverAsync();

        await File.WriteAllTextAsync(Path.Combine(world.StateDirectory, "roots", "1", "epoch"), Guid.NewGuid().ToString("N"), Cancel);
        await world.StartFromStateAsync(world.StateDirectory);
        await SettleAsync(world);

        Assert.Contains("belongs to an earlier setup of this folder", Assert.Single(world.Driver!.Journal.Quarantines.OfRoot(root.Id)).Reason, StringComparison.Ordinal);
        Assert.Empty(world.RemoteEffects(root));
        AssertSettled(world, root);
    }

    /// <summary>
    /// An older copy of the whole state, restored after a deletion settled, brings nothing back,
    /// because the engine reconciles the live trees rather than replaying its old view.
    /// </summary>
    [Fact]
    public async Task OlderCopyOfTheStateRestoredAfterADeletionBringsNothingBack()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("gone.txt", Content("gone", 1)), ("kept.txt", Content("kept", 1)));
        var older = world.CopyState();

        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        await SettleAsync(world);
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt"));
        await world.StopDriverAsync();

        await world.StartFromStateAsync(older);
        await SettleAsync(world);

        AssertSettled(world, root);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "gone.txt")));
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt"));
    }

    /// <summary>
    /// Rebinding a root to other storage starts a new epoch, quarantines the old state and adopts the
    /// new storage against the remote folder without removing anything on either side.
    /// </summary>
    [Fact]
    public async Task RebindingToOtherStorageAdoptsAndRemovesNothing()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("same.txt", Content("same", 1)), ("differs.txt", Content("differs", 1)), ("only-old.txt", Content("old", 1)));
        world.Write("r2", "same.txt", Content("same", 1));
        world.Write("r2", "differs.txt", Content("differs", 2, 3000));
        world.Write("r2", "only-new.txt", Content("new", 1));
        var before = world.LocalSnapshot("r");

        var rebound = await world.Driver!.RebindAsync(root.Id, LocalRootBinding.Probe(world.RootPath("r2")), Cancel);
        await SettleAsync(world);

        Assert.NotEqual(root.Epoch, rebound.Epoch);
        Assert.Contains("belongs to an earlier setup of this folder", Assert.Single(world.Driver.Journal.Quarantines.OfRoot(root.Id)).Reason, StringComparison.Ordinal);
        var effects = world.RemoteEffects(root);
        Assert.DoesNotContain(effects, effect => effect.Operation is "trash" or "delete" or "write-revision" or "move");
        Assert.Equal(world.LocalSnapshot("r2"), world.RemoteTree(root).Snapshot());
        Assert.Equal(Content("old", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r2"), "only-old.txt"), Cancel));

        // The engine keeps both versions of the differing file under its name-clash rule; which one is renamed is its choice.
        var versions = world.LocalSnapshot("r2").Where(entry => entry.Key.StartsWith("differs", StringComparison.Ordinal)).Select(entry => entry.Value).ToHashSet();
        Assert.Equal(new[] { Digest(Content("differs", 1)), Digest(Content("differs", 2, 3000)) }.Order(), versions.Order());
        Assert.Equal(before, world.LocalSnapshot("r"));
    }

    /// <summary>
    /// The name-clash copy the engine makes when a rebinding adopts a differing file is recorded once as an engine conflict,
    /// naming the file it stands for, like every copy the engine makes.
    /// </summary>
    [Fact]
    public async Task ANameClashCopyMadeByAdoptionIsRecordedOnce()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("differs.txt", Content("differs", 1)));
        world.Write("r2", "differs.txt", Content("differs", 2, 3000));

        await world.Driver!.RebindAsync(root.Id, LocalRootBinding.Probe(world.RootPath("r2")), Cancel);
        await SettleAsync(world);

        var copy = Assert.Single(world.LocalSnapshot("r2").Keys, path => EngineConflictRecorder.OriginalOf(path) is not null);
        var record = Assert.Single(world.Driver.Journal.Conflicts.Open(root.Id), conflict => conflict.Kind == EngineConflictRecorder.ConflictKind);
        Assert.Equal((copy, "differs.txt"), (record.RecoveryPath, record.OriginalPath));
    }

    /// <summary>
    /// A name-clash copy the engine makes of a file whose name already carries a conflict marker is a new copy, recorded
    /// against the name it was made from.
    /// </summary>
    [Fact]
    public async Task ACopyMadeFromACopyIsRecorded()
    {
        const string Earlier = "differs (# Name clash 2026-10-20 abcdefC #).txt";
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, (Earlier, Content("differs", 1)));
        world.Write("r2", Earlier, Content("differs", 2, 3000));

        await world.Driver!.RebindAsync(root.Id, LocalRootBinding.Probe(world.RootPath("r2")), Cancel);
        await SettleAsync(world);

        // The earlier copy downloaded into the new folder is recorded once in its own right; the new copy is recorded
        // against it.
        var copy = Assert.Single(world.LocalSnapshot("r2").Keys, path => path != Earlier && EngineConflictRecorder.OriginalOf(path) == Earlier);
        var record = Assert.Single(world.Driver.Journal.Conflicts.Open(root.Id), conflict => conflict.Kind == EngineConflictRecorder.ConflictKind && conflict.RecoveryPath == copy);
        Assert.Equal(Earlier, record.OriginalPath);
    }

    /// <summary>
    /// A copy carrying the engine's conflict marker is recorded once however often it is downloaded: a rebinding that
    /// brings it down again over fresh engine state leaves the one open record it already has.
    /// </summary>
    [Fact]
    public async Task ACopyDownloadedAgainIsNotRecordedAgain()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));
        world.WebAdd(root, "new (# Delete conflict 2026-10-16 ifkmpsC #).bin", Content("copy", 1));
        await SettleAsync(world);
        var first = Assert.Single(world.Driver!.Journal.Conflicts.Open(root.Id), conflict => conflict.Kind == EngineConflictRecorder.ConflictKind);
        Directory.CreateDirectory(world.RootPath("r2"));

        await world.Driver.RebindAsync(root.Id, LocalRootBinding.Probe(world.RootPath("r2")), Cancel);
        await SettleAsync(world);

        Assert.True(File.Exists(Path.Combine(world.RootPath("r2"), "new (# Delete conflict 2026-10-16 ifkmpsC #).bin")));
        Assert.Equal(first.Id, Assert.Single(world.Driver.Journal.Conflicts.Open(root.Id), conflict => conflict.Kind == EngineConflictRecorder.ConflictKind).Id);
    }

    private static string Digest(byte[] content) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));

    /// <summary>Overwrites a store's header, as a torn write or a bad sector would, so it is no longer a database.</summary>
    internal static void Damage(string path)
    {
        foreach (var log in new[] { path + "-wal", path + "-shm" })
        {
            File.Delete(log);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
        stream.Write(new byte[100].Select((_, index) => (byte)(index * 37)).ToArray());
    }

    private static async Task<RegisteredRoot> SyncedAsync(DriverWorld world, params (string Path, byte[] Content)[] files)
    {
        var root = world.Register("r");
        foreach (var (path, content) in files)
        {
            world.Write("r", path, content);
        }

        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.RemoteEffects(root);
        return world.Registry.Roots().Single();
    }

    private static void AssertSettled(DriverWorld world, RegisteredRoot root)
    {
        var remote = world.RemoteTree(root).Snapshot();
        Assert.Equal(world.LocalSnapshot("r"), remote);
        Assert.DoesNotContain(remote.Keys, path => path.Contains("(# ", StringComparison.Ordinal));
    }
}
