using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Local deletions reaching Proton: a deleted file goes to Trash and never returns, a folder of thousands of files goes in
/// one request, deletions of every size and in bursts settle without a prompt, and an object recreated at the same path
/// is a new object.
/// </summary>
public sealed class DeletionTests
{
    [Fact]
    public async Task DeletedFileIsTrashedAndNeverReturns()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("d/gone.txt", Content("g", 1));
        world.WriteLocal("d/stays.txt", Content("s", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        File.Delete(world.Full("d/gone.txt"));
        await world.SyncAsync();
        await world.RestartHostAsync();
        await world.SyncAsync();

        world.AssertConverged();
        Assert.False(File.Exists(world.Full("d/gone.txt")));
        var effects = world.RemoteEffects();
        Assert.Single(effects, effect => effect.Operation == "trash");
        Assert.DoesNotContain(effects, effect => effect.Operation == "create-file");
    }

    [Fact]
    public async Task FolderOfTwoThousandFilesIsTrashedInOneRequestBesideItsSibling()
    {
        await using var world = await StartedAsync();
        for (var index = 0; index < 2000; index++)
        {
            world.WriteLocal($"big/f{index:D4}.txt", Content($"big/{index}", 1, 64));
        }

        world.WriteLocal("sibling/kept.txt", Content("kept", 1));
        await world.SyncAsync(maxPasses: 200);
        world.AssertConverged();
        world.RemoteEffects();

        Directory.Delete(world.Full("big"), recursive: true);
        await world.SyncAsync();
        var deletion = world.RemoteEffects();
        await world.RestartHostAsync();
        await world.SyncAsync();

        Assert.Equal("trash", Assert.Single(deletion).Operation);
        Assert.StartsWith("big (2001 objects)", Assert.Single(deletion).Path, StringComparison.Ordinal);
        Assert.Empty(world.RemoteEffects());
        Assert.False(Directory.Exists(world.Full("big")));
        Assert.NotNull(world.RemoteNode("sibling/kept.txt"));
        world.AssertConverged();
    }

    [Fact]
    public async Task EmptyingAVerifiedRootConvergesWithoutAPrompt()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("x/1.txt", Content("1", 1));
        world.WriteLocal("y.txt", Content("y", 1));
        await world.SyncAsync();

        foreach (var entry in Directory.GetFileSystemEntries(world.RootPath))
        {
            if (Directory.Exists(entry))
            {
                Directory.Delete(entry, recursive: true);
            }
            else
            {
                File.Delete(entry);
            }
        }

        await world.SyncAsync();

        Assert.Empty(world.RemoteSnapshot());
        world.AssertConverged();
    }

    [Fact]
    public async Task DeletionsOfEverySizeProceedAutomatically()
    {
        await using var world = await StartedAsync();
        foreach (var count in new[] { 1, 50, 500 })
        {
            for (var index = 0; index < count; index++)
            {
                world.WriteLocal($"set{count}/f{index}.txt", Content($"{count}/{index}", 1, 32));
            }
        }

        world.WriteLocal("kept.txt", Content("kept", 1));
        await world.SyncAsync(maxPasses: 120);
        world.RemoteEffects();

        foreach (var count in new[] { 1, 50, 500 })
        {
            Directory.Delete(world.Full($"set{count}"), recursive: true);
        }

        await world.SyncAsync();

        Assert.Equal(3, world.RemoteEffects().Count(effect => effect.Operation == "trash"));
        Assert.Equal("kept.txt", Assert.Single(world.RemoteSnapshot().Keys));
    }

    [Fact]
    public async Task DeletionBurstSpreadAcrossPassesSettlesCompletely()
    {
        await using var world = await StartedAsync();
        for (var index = 0; index < 40; index++)
        {
            world.WriteLocal($"burst/f{index}.txt", Content($"burst/{index}", 1, 32));
        }

        await world.SyncAsync();

        for (var index = 0; index < 20; index++)
        {
            File.Delete(world.Full($"burst/f{index}.txt"));
        }

        await world.Host!.RunUntilQuiescentAsync(maxPasses: 1, Cancel);
        for (var index = 20; index < 40; index++)
        {
            File.Delete(world.Full($"burst/f{index}.txt"));
        }

        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal("burst", Assert.Single(world.RemoteSnapshot().Keys));
    }

    [Fact]
    public async Task ObjectRecreatedAtTheSamePathIsANewObject()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("r.txt", Content("r", 1));
        await world.SyncAsync();
        var original = world.RemoteNode("r.txt")!.Id;

        File.Delete(world.Full("r.txt"));
        await world.SyncAsync();
        world.WriteLocal("r.txt", Content("r", 2));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.NotEqual(original, world.RemoteNode("r.txt")!.Id);
        Assert.Equal(Content("r", 2), world.RemoteNode("r.txt")!.Content);
    }
}
