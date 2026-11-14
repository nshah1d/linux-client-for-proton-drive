using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The remote reports the client's own changes back through its change feed, as Proton's volume feed does, and those
/// echoes cost the client no remote reads it does not need: a removal the client made comes back as a deletion with
/// nothing local left to keep, and several updates about one removed object in a batch are checked once. Each check is
/// a read of the node and of every folder above it, so a needless one costs as many requests as the node is deep.
/// </summary>
public sealed class EchoCostTests
{
    [Fact]
    public async Task EchoesOfTheClientsOwnRemovalsCostNoRemoteReads()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var root = world.Register("r");
        const int files = 50;
        for (var index = 0; index < files; index++)
        {
            world.Write("r", $"d/e{index:D2}.bin", Content("echo", index));
        }

        await world.StartDriverAsync();
        await SettleAsync(world);

        for (var index = 0; index < files; index++)
        {
            File.Delete(Path.Combine(world.RootPath("r"), "d", $"e{index:D2}.bin"));
        }

        var before = Assert.Single(world.Driver!.Work()).Total;
        var passes = await SettleAsync(world);
        var done = WorkCounters.Between(before, Assert.Single(world.Driver!.Work()).Total);

        Assert.True(done[WorkKind.EventsDelivered] >= files, $"{done[WorkKind.EventsDelivered]} entries delivered; the echoes were not exercised");
        Assert.True(done[WorkKind.RemoteInspections] <= passes, $"{done[WorkKind.RemoteInspections]} inspections over {passes} passes");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// Deletions Proton reports by identity alone, as it does for every object of a Trash emptied for good, are confirmed in
    /// one read for a whole batch, however many there are, rather than one read and one proof of the root each.
    /// </summary>
    [Fact]
    public async Task DeletionsByIdentityAloneInABatchAreReadInOneCall()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);

        world.Events(root).Push([.. Enumerable.Range(0, 50).Select(index => new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = $"purged-{index:D2}" })]);
        var before = Assert.Single(world.Driver!.Work()).Total;
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var done = WorkCounters.Between(before, Assert.Single(world.Driver!.Work()).Total);

        Assert.True(done[WorkKind.RemoteInspections] <= 2, $"{done[WorkKind.RemoteInspections]} inspections for one batch of 50 deletions");
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    [Fact]
    public async Task SeveralUpdatesAboutOneRemovedObjectInABatchAreCheckedOnce()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "gone.txt", Content("gone", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt")!;
        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        await SettleAsync(world);

        world.PublishChangedInOneBatch(root, node, times: 5);
        var before = Assert.Single(world.Driver!.Work()).Total;
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var done = WorkCounters.Between(before, Assert.Single(world.Driver!.Work()).Total);

        // One inspection is the pass's own check that the root's remote folder can still be reached.
        Assert.Equal(2L, done[WorkKind.RemoteInspections]);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "gone.txt")));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    [Fact]
    public async Task UpdatesAboutManyRemovedObjectsInABatchAreReadInOneCall()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        const int files = 30;
        for (var index = 0; index < files; index++)
        {
            world.Write("r", $"d/gone{index:D2}.txt", Content("gone", index));
        }

        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await SettleAsync(world);
        var tree = world.RemoteTree(root);
        var nodes = Enumerable.Range(0, files).Select(index => tree.FindPath(tree.Root, $"d/gone{index:D2}.txt")!).ToList();
        for (var index = 0; index < files; index++)
        {
            File.Delete(Path.Combine(world.RootPath("r"), "d", $"gone{index:D2}.txt"));
        }

        await SettleAsync(world);

        world.PublishChangedInOneBatch(root, nodes);
        var before = Assert.Single(world.Driver!.Work()).Total;
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var done = WorkCounters.Between(before, Assert.Single(world.Driver!.Work()).Total);

        // One inspection is the pass's own check that the root's remote folder can still be reached.
        Assert.Equal(2L, done[WorkKind.RemoteInspections]);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>Passes until the root is up to date, returning how many passes that took.</summary>
    private static async Task<int> SettleAsync(DriverWorld world, int passes = 6)
    {
        for (var pass = 1; pass <= passes; pass++)
        {
            if (Assert.Single(await world.PassAsync()).State == RootState.UpToDate)
            {
                return pass;
            }
        }

        Assert.Fail($"the root did not settle within {passes} driver passes");
        return passes;
    }
}
