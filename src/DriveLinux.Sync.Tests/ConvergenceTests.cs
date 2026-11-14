using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A root coming into agreement with Proton: an existing folder seeded once in place, a restart that uploads nothing,
/// edits sent as exact revisions, renames and moves keeping their remote identity, and web additions downloaded in place.
/// </summary>
public sealed class ConvergenceTests
{
    [Fact]
    public async Task ExistingDirectorySeedsOnceInPlaceAndThenStaysQuiet()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("docs/a.txt", Content("a", 1));
        world.WriteLocal("docs/deep/b.bin", Content("b", 1, 100_000));
        world.WriteLocal("top.txt", Content("t", 1));
        var before = world.LocalSnapshot();

        await world.SyncAsync();
        var seeding = world.RemoteEffects();
        await world.SyncAsync();

        Assert.Equal(before, world.LocalSnapshot());
        world.AssertConverged();
        Assert.Equal(3, seeding.Count(effect => effect.Operation == "create-file"));
        Assert.Equal(2, seeding.Count(effect => effect.Operation == "create-folder"));
        Assert.Empty(world.RemoteEffects());
    }

    [Fact]
    public async Task RestartWithTheRecordedStateUploadsNothing()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a.txt", Content("a", 1));
        world.WriteLocal("d/b.txt", Content("b", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        await world.RestartHostAsync();
        await world.SyncAsync();

        Assert.Empty(world.RemoteEffects());
        world.AssertConverged();
    }

    [Fact]
    public async Task EditsReachTheRemoteAsExactRevisions()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("e.txt", Content("e", 1));
        world.WriteLocal("same-size.txt", Content("s", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        world.WriteLocal("e.txt", Content("e", 2, 3000));
        world.WriteLocal("same-size.txt", Content("s", 2));
        File.SetLastWriteTimeUtc(world.Full("same-size.txt"), File.GetLastWriteTimeUtc(world.Full("same-size.txt")).AddSeconds(2));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(2, world.RemoteEffects().Count(effect => effect.Operation == "write-revision"));
    }

    [Fact]
    public async Task RenamesAndMovesKeepRemoteIdentity()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a/f.txt", Content("f", 1));
        world.WriteLocal("b/keep.txt", Content("k", 1));
        await world.SyncAsync();
        world.RemoteEffects();
        var file = world.RemoteNode("a/f.txt")!.Id;
        var folder = world.RemoteNode("a")!.Id;

        File.Move(world.Full("a/f.txt"), world.Full("b/renamed.txt"));
        Directory.Move(world.Full("a"), world.Full("a-renamed"));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(file, world.RemoteNode("b/renamed.txt")!.Id);
        Assert.Equal(folder, world.RemoteNode("a-renamed")!.Id);
        Assert.DoesNotContain(world.RemoteEffects(), effect => effect.Operation is "create-file" or "trash");
    }

    [Fact]
    public async Task WebAdditionsAreDownloadedInPlace()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("local.txt", Content("l", 1));
        await world.SyncAsync();

        world.WebAddFile("from-web/new.bin", Content("w", 1, 50_000));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(Content("w", 1, 50_000), await File.ReadAllBytesAsync(world.Full("from-web/new.bin"), Cancel));
        Assert.Empty(Directory.GetFiles(world.Full("from-web"), ".~*"));
    }
}
