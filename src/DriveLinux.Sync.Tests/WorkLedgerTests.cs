using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The work ledger counts a root's pass where its work crosses the client's boundaries, attributes it to that root alone
/// when roots pass side by side, and shows a pass with nothing to do reading, hashing and sending nothing.
/// </summary>
public sealed class WorkLedgerTests
{
    [Fact]
    public async Task APassCountsWhatItReadsHashesAndSendsAndAQuietPassSendsNothing()
    {
        await using var world = new DriverWorld();
        world.Register("r");
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        var sizes = new[] { 4096, 70_000, 300_000 };
        for (var index = 0; index < sizes.Length; index++)
        {
            world.Write("r", $"new-{index}.bin", Content("new", index, sizes[index]));
        }

        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var uploading = Assert.Single(world.Driver!.Work()).LastPass!;
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var quiet = Assert.Single(world.Driver!.Work()).LastPass!;

        Assert.True(uploading[WorkKind.RemoteChanges] >= sizes.Length, $"{uploading[WorkKind.RemoteChanges]} remote changes");
        Assert.True(uploading[WorkKind.BytesUploaded] >= sizes.Sum(), $"{uploading[WorkKind.BytesUploaded]} bytes uploaded");
        Assert.True(uploading[WorkKind.BytesHashed] >= sizes.Sum(), $"{uploading[WorkKind.BytesHashed]} bytes hashed");
        Assert.True(uploading[WorkKind.Opens] >= sizes.Length, $"{uploading[WorkKind.Opens]} opens");
        Assert.True(uploading[WorkKind.EnginePasses] > 0);
        Assert.True(uploading[WorkKind.RemoteRequests] > 0 && uploading[WorkKind.RemoteWaitMicroseconds] > 0);

        Assert.Equal((0L, 0L, 0L, 0L), (quiet[WorkKind.RemoteChanges], quiet[WorkKind.BytesUploaded], quiet[WorkKind.BytesHashed], quiet[WorkKind.BytesRead]));
        Assert.True(quiet[WorkKind.EnginePasses] > 0);
    }

    [Fact]
    public async Task WorkIsCountedForTheRootThatDidIt()
    {
        await using var world = new DriverWorld();
        var a = world.Register("a");
        var b = world.Register("b");
        world.Write("a", "kept.txt", Content("kept", 1));
        world.Write("b", "kept.txt", Content("kept", 2));
        await world.StartDriverAsync();
        Assert.All(await world.PassAsync(), status => Assert.Equal(RootState.UpToDate, status.State));

        world.Write("a", "busy.bin", Content("busy", 1, 200_000));
        Assert.All(await world.PassAsync(), status => Assert.Equal(RootState.UpToDate, status.State));
        var work = world.Driver!.Work();

        var busy = work.Single(root => root.RootId == a.Id).LastPass!;
        var idle = work.Single(root => root.RootId == b.Id).LastPass!;
        Assert.True(busy[WorkKind.BytesUploaded] >= 200_000);
        Assert.Equal((0L, 0L), (idle[WorkKind.BytesUploaded], idle[WorkKind.RemoteChanges]));
    }

    [Fact]
    public void AnAttributionScopeRestoresTheOneBeforeIt()
    {
        var outer = new WorkCounters();
        var inner = new WorkCounters();
        using (WorkLedger.Attribute(outer))
        {
            WorkLedger.Count(WorkKind.Opens);
            using (WorkLedger.Attribute(inner))
            {
                WorkLedger.Count(WorkKind.Opens, 2);
            }

            WorkLedger.Count(WorkKind.Opens);
        }

        WorkLedger.Count(WorkKind.Opens, 5);
        Assert.Equal((2L, 2L), (outer[WorkKind.Opens], inner[WorkKind.Opens]));
        Assert.Null(WorkLedger.Current);
    }
}
