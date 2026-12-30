using DriveLinux.Local.Native;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The inotify source driving the engine: an unchanged tree costs nothing, an edit that keeps size and time reaches the
/// remote as one revision whether or not anything watched it, a lost watch still converges, and a root that cannot be
/// watched whole is refused rather than watched in part.
/// </summary>
public sealed class WatcherTests
{
    private static readonly DateTime Pinned = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task UnchangedTreeUploadsNothingAfterARestart()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a.txt", Content("a", 1));
        world.WriteLocal("d/b.txt", Content("b", 1));
        world.WriteLocal("d/e/c.txt", Content("c", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        await world.RestartHostAsync();
        await world.SyncAsync();

        Assert.Empty(world.RemoteEffects());
        world.AssertConverged();
    }

    /// <summary>Watched, an edit keeping size and time reaches the remote as exactly one new revision, through the content stamp.</summary>
    [Fact]
    public async Task EditKeepingSizeAndTimeReachesTheRemoteAsOneRevision()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("f.bin", Content("f", 1));
        File.SetLastWriteTimeUtc(world.Full("f.bin"), Pinned);
        await world.SyncAsync();
        world.RemoteEffects();

        StealthEdit(world, "f.bin", Content("f", 2));
        await world.SyncAsync();

        Assert.Equal(("write-revision", "f.bin"), Assert.Single(world.RemoteEffects()));
        Assert.Equal(Content("f", 2), world.RemoteNode("f.bin")!.Content);
        world.AssertConverged();
    }

    /// <summary>Across a stop, an edit keeping size and time is found by the status change time and the recorded digest.</summary>
    [Fact]
    public async Task EditKeepingSizeAndTimeWhileStoppedReachesTheRemote()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("f.bin", Content("f", 1));
        File.SetLastWriteTimeUtc(world.Full("f.bin"), Pinned);
        world.WriteLocal("other.bin", Content("other", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        await world.StopHostAsync();
        StealthEdit(world, "f.bin", Content("f", 2));
        await world.StartHostAsync();
        await world.SyncAsync();

        Assert.Equal(("write-revision", "f.bin"), Assert.Single(world.RemoteEffects()));
        Assert.Equal(Content("f", 2), world.RemoteNode("f.bin")!.Content);
    }

    [Fact]
    public async Task RenameWhileStoppedMovesWithoutUploading()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("d/f.bin", Content("f", 1));
        await world.SyncAsync();
        var identity = world.RemoteNode("d/f.bin")!.Id;
        world.RemoteEffects();

        await world.StopHostAsync();
        File.Move(world.Full("d/f.bin"), world.Full("g.bin"));
        await world.StartHostAsync();
        await world.SyncAsync();

        Assert.Equal(("move", "g.bin"), Assert.Single(world.RemoteEffects()));
        Assert.Equal(identity, world.RemoteNode("g.bin")!.Id);
        world.AssertConverged();
    }

    /// <summary>
    /// A folder created in the same moment as a file elsewhere that cannot be opened, which only a listing can represent,
    /// reaches the remote whole, a file named after a folder beside it included, and so does a file written in it later.
    /// </summary>
    [Fact]
    public async Task AFolderCreatedBesideAFileThatCannotBeOpenedReachesTheRemoteWhole()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("h/f.txt", Content("f", 1));
        await world.SyncAsync();

        world.Local.RefusedOpen = path => path == "h/locked.txt" ? Linux.EACCES : null;
        world.WriteLocal("h/locked.txt", Content("locked", 1));
        world.WriteLocal("new/slice/part.mjs", Content("part", 1));
        world.WriteLocal("new/slice.mjs", Content("slice", 1));
        await world.SyncAsync();

        Assert.Equal(Content("part", 1), world.RemoteNode("new/slice/part.mjs")?.Content);
        Assert.Equal(Content("slice", 1), world.RemoteNode("new/slice.mjs")?.Content);

        world.WriteLocal("new/slice/later.mjs", Content("later", 1));
        await world.SyncAsync();

        Assert.Equal(Content("later", 1), world.RemoteNode("new/slice/later.mjs")?.Content);
    }

    /// <summary>
    /// A folder moved into one created in the same moment is moved on the remote, its files keeping their nodes, and a file
    /// written in it later follows.
    /// </summary>
    [Fact]
    public async Task AFolderMovedIntoANewOneKeepsItsNodesAndGoesOnSynchronising()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("d/sub/f.txt", Content("f", 1));
        await world.SyncAsync();
        var node = world.RemoteNode("d/sub/f.txt")!.Id;

        Directory.CreateDirectory(world.Full("new"));
        Directory.Move(world.Full("d/sub"), world.Full("new/sub"));
        await world.SyncAsync();
        Assert.Equal(node, world.RemoteNode("new/sub/f.txt")?.Id);

        world.WriteLocal("new/sub/later.txt", Content("later", 1));
        await world.SyncAsync();

        world.AssertConverged();
    }

    /// <summary>
    /// Files moved into a folder created in the same moment, as when a collection is sorted into folders, are moved on the
    /// remote and none of their content is sent again, by the pass that finds them or by a whole read after it.
    /// </summary>
    [Fact]
    public async Task FilesMovedIntoANewFolderAreMovedAndNotSentAgain()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a.jpg", Content("a", 1));
        world.WriteLocal("b.jpg", Content("b", 1));
        File.SetLastWriteTimeUtc(world.Full("b.jpg"), Pinned);
        await world.SyncAsync();
        world.RemoteEffects();

        Directory.CreateDirectory(world.Full("2026/01"));
        File.Move(world.Full("a.jpg"), world.Full("2026/01/a.jpg"));
        File.Move(world.Full("b.jpg"), world.Full("2026/01/b.jpg"));
        await world.SyncAsync();
        world.LocalEvents.RequestRescan();
        await world.SyncAsync();

        world.AssertConverged();
        Assert.DoesNotContain(world.RemoteEffects(), effect => effect.Operation is "create-file" or "write-revision" or "trash");
    }

    /// <summary>
    /// A file deleted in the same moment as one that cannot be opened is made in the folder above its own, and written again
    /// while that one still refuses the folder's listing, is one edited file to the remote once the other is gone: its node
    /// stays and nothing is trashed.
    /// </summary>
    [Fact]
    public async Task AFileWrittenAgainBeneathAFolderThatCannotBeListedKeepsItsNode()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("h/f.txt", Content("f", 1));
        world.WriteLocal("h/d/x.txt", Content("x", 1));
        await world.SyncAsync();
        var node = world.RemoteNode("h/d/x.txt")!.Id;
        world.RemoteEffects();

        world.Local.RefusedOpen = path => path == "h/locked.txt" ? Linux.EACCES : null;
        File.Delete(world.Full("h/d/x.txt"));
        world.WriteLocal("h/locked.txt", Content("locked", 1));
        await world.SyncAsync();
        world.WriteLocal("h/d/x.txt", Content("x", 2));
        await world.SyncAsync();
        File.Delete(world.Full("h/locked.txt"));
        await world.SyncAsync();

        world.AssertConverged();
        Assert.Equal(node, world.RemoteNode("h/d/x.txt")?.Id);
        Assert.DoesNotContain(world.RemoteEffects(), effect => effect.Operation is "trash" or "delete");
    }

    /// <summary>
    /// A folder whose file was just written leaves its place, and reaches its new one only once the watcher is reading the
    /// events of its leaving. It is moved on the remote with the file it holds, whose new content follows it, and nothing
    /// is trashed while it lies on the disk.
    /// </summary>
    [Fact]
    public async Task AFolderFoundAgainAfterItsDepartureWasReadKeepsItsFiles()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a/sub/f.txt", Content("f", 1));
        world.WriteLocal("b/other.txt", Content("other", 1));
        await world.SyncAsync();
        var node = world.RemoteNode("a/sub/f.txt")!.Id;
        world.RemoteEffects();

        var between = Path.Combine(world.Container, "between");
        world.WriteLocal("a/sub/f.txt", Content("f", 2));
        Directory.Move(world.Full("a/sub"), between);
        world.Local.RefusedOpen = path =>
        {
            if (path == "a/sub" && Directory.Exists(between))
            {
                Directory.Move(between, world.Full("b/sub"));
            }

            return null;
        };
        await world.SyncAsync();

        Assert.False(Directory.Exists(between));
        world.AssertConverged();
        Assert.Equal(node, world.RemoteNode("b/sub/f.txt")?.Id);
        Assert.DoesNotContain(world.RemoteEffects(), effect => effect.Operation is "trash" or "delete");
    }

    /// <summary>
    /// Once the queue overflows, later events are lost, including the write that would have advanced
    /// a stamp and the creation of a new file, and the re-read that follows still finds each change without uploading
    /// what did not change.
    /// </summary>
    [Fact]
    public async Task OverflowedQueueStillConvergesWithoutRepeatedUploads()
    {
        await using var world = await StartedAsync();
        world.WriteLocal("a.log", Content("a", 1, 16));
        world.WriteLocal("b.log", Content("b", 1, 16));
        world.WriteLocal("stealth.bin", Content("stealth", 1));
        File.SetLastWriteTimeUtc(world.Full("stealth.bin"), Pinned);
        world.WriteLocal("still.bin", Content("still", 1));
        await world.SyncAsync();
        world.RemoteEffects();

        var limit = int.Parse(await File.ReadAllTextAsync("/proc/sys/fs/inotify/max_queued_events", Cancel), System.Globalization.CultureInfo.InvariantCulture);
        await using (var a = new FileStream(world.Full("a.log"), FileMode.Append))
        await using (var b = new FileStream(world.Full("b.log"), FileMode.Append))
        {
            // Alternating writes are never merged in the queue, so each one takes a slot.
            for (var write = 0; write <= limit; write++)
            {
                var target = write % 2 == 0 ? a : b;
                target.WriteByte((byte)write);
                await target.FlushAsync(Cancel);
            }
        }

        // The queue is full, so neither change below leaves an event.
        StealthEdit(world, "stealth.bin", Content("stealth", 2));
        world.WriteLocal("late.bin", Content("late", 1));
        await world.SyncAsync();

        world.AssertConverged();
        var effects = world.RemoteEffects();
        Assert.Equal(["a.log", "b.log", "stealth.bin"], effects.Where(effect => effect.Operation == "write-revision").Select(effect => effect.Path).Order());
        Assert.Contains(("create-file", "late.bin"), effects);
        Assert.DoesNotContain(effects, effect => effect.Path == "still.bin");
    }

    /// <summary>
    /// A root with more directories than the user's watch limit allows is refused with the reason, sends and changes nothing
    /// on either side however often it is passed, and synchronises once every directory can be watched.
    /// </summary>
    [Fact]
    public async Task RootWiderThanTheWatchLimitIsRefusedUntilItCanBeWatched()
    {
        await using var world = new DriverWorld { UserWatchLimit = () => 1 };
        var root = world.Register("r");
        world.Write("r", "d/e/f.txt", Content("f", 1));
        await world.StartDriverAsync();

        for (var pass = 0; pass < 2; pass++)
        {
            var status = Assert.Single(await world.PassAsync());
            Assert.Equal(RootState.Unwatchable, status.State);
            Assert.Contains("limit of 1 folder watches was reached", status.Reason, StringComparison.Ordinal);
            world.Write("r", $"d/e/late{pass}.txt", Content($"late{pass}", 1));
        }

        Assert.Empty(world.RemoteEffects(root));
        Assert.Empty(world.RemoteTree(root).Snapshot());

        await world.StopDriverAsync();
        world.UserWatchLimit = null;
        await world.StartFromStateAsync(world.StateDirectory);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A watched root that grows past the user's watch limit is refused at the next pass, with nothing removed on either
    /// side, rather than going on with part of it watched.
    /// </summary>
    [Fact]
    public async Task RootGrowingPastTheWatchLimitIsRefused()
    {
        await using var world = new DriverWorld { UserWatchLimit = () => 3 };
        var root = world.Register("r");
        world.Write("r", "d/f.txt", Content("f", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.RemoteEffects(root);

        for (var index = 0; index < 4; index++)
        {
            world.Write("r", $"n{index}/g.txt", Content($"g{index}", 1));
        }

        RootStatus? status = null;
        for (var pass = 0; pass < 3 && status?.State != RootState.Unwatchable; pass++)
        {
            status = Assert.Single(await world.PassAsync());
        }

        Assert.Equal(RootState.Unwatchable, status!.State);
        Assert.Contains("limit of 3 folder watches was reached", status.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "trash" or "delete");
        Assert.True(File.Exists(Path.Combine(world.RootPath("r"), "d/f.txt")));
    }

    /// <summary>
    /// A root given more directories than the user's watch limit allows while the service is stopped is refused at its
    /// first pass after the start, with the reason, and sends nothing of them, whether the directories lie side by side in
    /// one folder or one inside another.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootGivenMoreDirectoriesThanTheWatchLimitWhileStoppedIsRefusedAtItsFirstPass(bool nested)
    {
        await using var world = new DriverWorld { UserWatchLimit = () => 5 };
        var root = world.Register("r");
        world.Write("r", "f.txt", Content("f", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.RemoteEffects(root);
        await world.StopDriverAsync();

        var path = Path.Combine(world.RootPath("r"), "added");
        for (var index = 0; index < 6; index++)
        {
            path = nested ? Path.Combine(path, $"d{index}") : Path.Combine(world.RootPath("r"), "added", $"d{index}");
            Directory.CreateDirectory(path);
        }

        await world.StartFromStateAsync(world.StateDirectory);
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.Unwatchable, status.State);
        Assert.Contains("limit of 5 folder watches was reached", status.Reason, StringComparison.Ordinal);
        Assert.Empty(world.RemoteEffects(root));
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "added"));
    }

    [Fact]
    public async Task WatchedRootIsNotRefused()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/f.txt", Content("f", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        world.Write("r", "d/g.txt", Content("g", 1));
        await world.PassAsync();

        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    private static void StealthEdit(World world, string relativePath, byte[] content)
    {
        var modified = File.GetLastWriteTimeUtc(world.Full(relativePath));
        File.WriteAllBytes(world.Full(relativePath), content);
        File.SetLastWriteTimeUtc(world.Full(relativePath), modified);
    }
}
