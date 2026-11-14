using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A root whose remote folder this account can no longer reach, as when its share is
/// withdrawn, is reported unreachable and keeps its local folder exactly as it was; a deletion Proton reports for a node
/// it can no longer show is never taken on trust; and a change the remote refuses at the account's role ends the run with
/// the root reported as refusing changes and every local change kept.
/// </summary>
public sealed class SharedRootTests
{
    /// <summary>
    /// With the remote folder out of reach, a pass runs no engine work: the root is reported
    /// unreachable, every local file stays where it is, nothing is sent, and the web deletions Proton reports for the
    /// nodes it can no longer show remove nothing locally. Once the folder can be reached again, the root is read whole and
    /// synchronises, a file added meanwhile with no event of its own included.
    /// </summary>
    [Fact]
    public async Task UnreachableRootKeepsItsLocalFolderExactlyAsItWas()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("dir/b.txt", Content("b", 1)));
        var before = world.LocalSnapshot("r");

        world.Inspector(root).RootGone = true;
        world.Write("r", "new.txt", Content("new", 1));
        world.RemoteTree(root).File(world.RemoteTree(root).Root, "while-away.txt", Content("away", 1));
        foreach (var path in new[] { "a.txt", "dir/b.txt" })
        {
            var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, path)!;
            world.Events(root).Push(new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = node.Id });
        }

        for (var pass = 0; pass < 2; pass++)
        {
            var status = Assert.Single(await world.PassAsync());
            Assert.Equal(RootState.RemoteUnreachable, status.State);
        }

        Assert.All(before, entry => Assert.Equal(entry.Value, world.LocalSnapshot("r")[entry.Key]));
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "new.txt")));
        Assert.Empty(world.RemoteEffects(root));
        var recovery = Path.Combine(world.RootPath("r"), ".ProtonDriveLinux", "Recovery");
        Assert.False(Directory.Exists(recovery) && Directory.EnumerateFileSystemEntries(recovery).Any());

        Assert.True(world.Events(root).WholeReadsRequested > 0);

        // A file added while the folder was out of reach published no event; only the whole read the root asked for finds it.
        world.Inspector(root).RootGone = false;
        await SettleAsync(world, passes: 6);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Equal(Content("away", 1), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "while-away.txt")));
    }

    /// <summary>
    /// A deletion that carries only a node's identity, as one for a node that can no longer be read
    /// does, is held while the node cannot be read, so the local file stays.
    /// </summary>
    [Fact]
    public async Task DeletionByIdentityAloneIsHeldWhileTheNodeCannotBeRead()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "kept.txt")!;

        world.Inspector(root).Unreadable = true;
        world.Events(root).Push(new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = node.Id });
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.NotEqual(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        }

        Assert.Equal(Content("kept", 1), File.ReadAllBytes(Path.Combine(world.RootPath("r"), "kept.txt")));
    }

    /// <summary>
    /// A change the remote refuses at the account's role ends the run at the first refusal rather
    /// than being retried on every engine pass; the root is reported as refusing changes, the refused file is listed, every
    /// local change is kept and nothing is removed on either side. Once the role allows changes again, the file is sent once.
    /// </summary>
    [Fact]
    public async Task RefusedChangeEndsTheRunAndKeepsEveryLocalChange()
    {
        await using var world = new DriverWorld();
        var refusing = true;
        var attempts = 0;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
        {
            if (operation != "create-file" || path != "viewer.txt")
            {
                return null;
            }

            attempts++;
            return refusing ? FileSystemErrorCode.UnauthorizedAccess : null;
        };
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.Write("r", "viewer.txt", Content("viewer", 1));
        for (var pass = 1; pass <= 2; pass++)
        {
            var status = Assert.Single(await world.PassAsync());
            Assert.Equal(RootState.ChangesRefused, status.State);
            Assert.Contains(status.Failures, failure => failure.Path == "viewer.txt" && failure.Code == FileSystemErrorCode.UnauthorizedAccess);
            Assert.Equal(pass, attempts);
        }

        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "viewer.txt")));
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "kept.txt")));
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");

        refusing = false;
        await SettleAsync(world, passes: 8);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "viewer.txt"));
    }
}
