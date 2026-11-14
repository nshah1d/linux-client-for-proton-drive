using DriveLinux.Testing;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The root's storage reached through a new mount, made here by mounting the root directory over itself: the same
/// registered source reconnects without a rebind, nothing begun on the earlier mount commits, and the root is read again
/// whole on the new mount with its baseline, pending intent and removal suppression kept.
/// </summary>
public sealed class MountChangeTests
{
    /// <summary>
    /// A download whose commit comes after the root's mount changed commits nothing; the next pass pins the new mount,
    /// reads the root again and downloads the revision once.
    /// </summary>
    [Fact]
    public async Task DownloadAfterAMountChangeCommitsNothingFromTheEarlierMount()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));
        var path = world.RootPath("r");
        var mounted = false;
        world.CrashWhen = point =>
        {
            if (!mounted && point == "local:create-revision:before:a.txt")
            {
                mounted = true;
                Os.BindMount(path, path);
            }

            return false;
        };

        try
        {
            world.WebEdit(root, "a.txt", Content("a-web", 2));
            await world.PassAsync();
            Assert.True(mounted);
            Assert.DoesNotContain("local:create-revision:after:a.txt", world.Points);
            Assert.Equal(Content("a", 1), await File.ReadAllBytesAsync(Path.Combine(path, "a.txt"), Cancel));

            await SettleAsync(world, passes: 4);

            AssertSettled(world, root);
            Assert.Equal(Content("a-web", 2), await File.ReadAllBytesAsync(Path.Combine(path, "a.txt"), Cancel));
            Assert.Single(world.Points, point => point == "local:create-revision:after:a.txt");
            Assert.Empty(world.Driver!.Journal.Conflicts.Open(root.Id));
        }
        finally
        {
            Os.Unmount(path);
        }
    }

    /// <summary>
    /// An upload whose content was read while the root's mount changed is not committed; after the next pass reads the
    /// root again on the new mount, the file is uploaded once with its exact content.
    /// </summary>
    [Fact]
    public async Task UploadReadAcrossAMountChangeIsNotCommitted()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));
        var path = world.RootPath("r");
        var mounted = false;
        world.CrashWhen = point =>
        {
            if (!mounted && point == "local:read:opened:up.bin")
            {
                mounted = true;
                Os.BindMount(path, path);
            }

            return false;
        };

        try
        {
            world.Write("r", "up.bin", Content("up", 1, 256 * 1024));
            await world.PassAsync();
            Assert.True(mounted);
            Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "up.bin"));

            await SettleAsync(world, passes: 4);

            AssertSettled(world, root);
            Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "up.bin"));
        }
        finally
        {
            Os.Unmount(path);
        }
    }

    /// <summary>
    /// Other storage mounted over the root while an upload is read ends the pass at once, with the root reported as its
    /// storage changed rather than left showing the pass before; nothing read across the change is committed, and once the
    /// storage is back the file is uploaded once.
    /// </summary>
    [Fact]
    public async Task StorageReplacedDuringAPassEndsThePassAndIsReported()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));
        var path = world.RootPath("r");
        var decoy = Directory.CreateDirectory(Path.Combine(world.Container, "decoy")).FullName;
        var mounted = false;
        world.CrashWhen = point =>
        {
            if (!mounted && point == "local:read:opened:up.bin")
            {
                mounted = true;
                Os.BindMount(decoy, path);
            }

            return false;
        };

        try
        {
            world.Write("r", "up.bin", Content("up", 1, 256 * 1024));
            var status = Assert.Single(await world.PassAsync());

            Assert.True(mounted);
            Assert.Equal(RootState.StorageChanged, status.State);
            Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "up.bin"));
        }
        finally
        {
            Os.Unmount(path);
        }

        await SettleAsync(world, passes: 4);
        AssertSettled(world, root);
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "up.bin"));
    }

    /// <summary>
    /// A local removal made before the mount changed still reaches the remote once after it, and a stale web update for
    /// the removed file brings nothing back.
    /// </summary>
    [Fact]
    public async Task PendingRemovalAndItsSuppressionSurviveAMountChange()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("gone.txt", Content("gone", 1)), ("kept.txt", Content("kept", 1)));
        var path = world.RootPath("r");
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt")!;

        File.Delete(Path.Combine(path, "gone.txt"));
        Os.BindMount(path, path);
        try
        {
            await SettleAsync(world, passes: 4);
            world.PublishChanged(root, node);
            await SettleAsync(world, passes: 4);

            AssertSettled(world, root);
            Assert.False(File.Exists(Path.Combine(path, "gone.txt")));
            Assert.Single(world.RemoteClient(root).Trash, trashed => trashed.StartsWith("gone.txt", StringComparison.Ordinal));
        }
        finally
        {
            Os.Unmount(path);
        }
    }

    private static void AssertSettled(DriverWorld world, RegisteredRoot root)
    {
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.DoesNotContain(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State is AttemptState.Uncertain or AttemptState.Dispatched);
    }
}
