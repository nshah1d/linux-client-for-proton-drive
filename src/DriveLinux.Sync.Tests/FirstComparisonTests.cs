using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A root's first comparison with its remote folder holds back the local files already on both sides. A local folder
/// whose listing is refused, as one holding two names that differ only in case is, has nothing to adopt when the remote
/// holds nothing beneath its path, so it does not stop the whole root; where the remote does hold files beneath it,
/// the comparison still stops, so no file on both sides is ever left unheld.
/// </summary>
public sealed class FirstComparisonTests
{
    /// <summary>
    /// With nothing remote beneath the folder, the comparison is made and the rest of the root is synchronised. The folder
    /// itself, listed by its parent, reaches the remote empty, and its contents stay on the local side alone, both names
    /// kept, until its listing succeeds.
    /// </summary>
    [Fact]
    public async Task AFolderThatCannotBeListedWithNothingRemoteBeneathItDoesNotStopTheRoot()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        WriteRoot(world);
        world.PrepareNextRemote("a", _ => { });

        var root = await AddAsync(world);
        for (var pass = 0; pass < 4; pass++)
        {
            await world.PassAsync();
        }

        Assert.False(world.Registry.AdoptionPending(root.Id));
        var remote = world.RemoteTree(root);
        Assert.NotNull(remote.FindPath(remote.Root, "keep.txt"));
        Assert.Empty(remote.FindPath(remote.Root, "shots")!.Children);
        Assert.True(File.Exists(Path.Combine(world.RootPath("a"), "shots", "Meta.png")));
        Assert.True(File.Exists(Path.Combine(world.RootPath("a"), "shots", "meta.png")));
    }

    /// <summary>
    /// With a remote file beneath the folder, found without regard to case as Proton finds names, the comparison stops as
    /// before: the root is reported failed, its adoption stays pending, and nothing reaches the remote.
    /// </summary>
    [Fact]
    public async Task AFolderThatCannotBeListedWithRemoteFilesBeneathItStillStopsTheComparison()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        WriteRoot(world);
        world.PrepareNextRemote("a", remote => remote.File(remote.Folder(remote.Root, "Shots"), "old.png", "old"u8.ToArray()));

        var root = await AddAsync(world);
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.Failed, status.State);
        Assert.Contains("Couldn't compare this folder with Proton Drive before the first sync", status.Reason, StringComparison.Ordinal);
        Assert.True(world.Registry.AdoptionPending(root.Id));
        var remote = world.RemoteTree(root);
        Assert.Null(remote.FindPath(remote.Root, "keep.txt"));
    }

    private static void WriteRoot(DriverWorld world)
    {
        world.Write("a", "keep.txt", "keep"u8.ToArray());
        world.Write("a", "shots/Meta.png", "upper"u8.ToArray());
        world.Write("a", "shots/meta.png", "lower"u8.ToArray());
    }

    private static async Task<RegisteredRoot> AddAsync(DriverWorld world)
    {
        var (_, digest) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel);
        var added = await world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel);
        Assert.Equal(OperationState.Completed, added.State);
        return Assert.Single(world.Registry.Roots());
    }
}
