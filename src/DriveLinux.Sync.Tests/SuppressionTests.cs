using DriveLinux.Testing;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A removal this client made stays removed against delayed or replayed remote evidence,
/// a deliberate restore on the web still comes back, and the record that suppresses stale evidence retires only when
/// nothing can replay the object any more.
/// </summary>
public sealed class SuppressionTests
{
    /// <summary>A delayed update for an object this client removed downloads nothing.</summary>
    [Fact]
    public async Task DelayedUpdateAfterALocalRemovalDownloadsNothing()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("gone.txt", Content("gone", 1)), ("kept.txt", Content("kept", 1)));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt")!;

        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        await SettleAsync(world);
        Assert.NotNull(world.RemoteTree(root).FindTrashed(node.Id));
        world.RemoteEffects(root);

        world.PublishChanged(root, node);
        await SettleAsync(world);

        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "gone.txt")));
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt"));
        Assert.Empty(world.RemoteEffects(root));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>Delayed updates for a removed folder and for a file inside it bring nothing back.</summary>
    [Fact]
    public async Task DelayedUpdatesForARemovedFolderAndItsContentsDownloadNothing()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("d/inner.txt", Content("inner", 1)), ("d/e/deep.txt", Content("deep", 1)), ("kept.txt", Content("kept", 1)));
        var tree = world.RemoteTree(root);
        var folder = tree.FindPath(tree.Root, "d")!;
        var inner = tree.FindPath(tree.Root, "d/inner.txt")!;
        var deep = tree.FindPath(tree.Root, "d/e/deep.txt")!;

        Directory.Delete(Path.Combine(world.RootPath("r"), "d"), recursive: true);
        await SettleAsync(world);
        world.RemoteEffects(root);

        world.PublishChanged(root, folder);
        world.PublishChanged(root, inner);
        world.PublishChanged(root, deep);
        await SettleAsync(world);

        Assert.False(Directory.Exists(Path.Combine(world.RootPath("r"), "d")));
        Assert.Empty(world.RemoteEffects(root));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    [Fact]
    public async Task RestoreOnTheWebAfterALocalRemovalComesBack()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("back.txt", Content("back", 1)), ("kept.txt", Content("kept", 1)));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "back.txt")!;

        File.Delete(Path.Combine(world.RootPath("r"), "back.txt"));
        await SettleAsync(world);

        world.WebRestore(root, node);
        await SettleAsync(world);

        Assert.Equal(Content("back", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "back.txt"), Cancel));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// The suppression record outlives every replay that could still find the object, and retires
    /// only once the object is gone for good from the remote.
    /// </summary>
    [Fact]
    public async Task SuppressionRetiresOnlyWhenTheObjectIsGoneForGood()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("gone.txt", Content("gone", 1)), ("kept.txt", Content("kept", 1)));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt")!;

        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        await SettleAsync(world);
        await world.RestartDriverAsync();
        world.PublishChanged(root, node);
        await SettleAsync(world);
        Assert.Contains(world.Driver!.Journal.Suppressions.Active(root.Id, world.Registry.Roots().Single().Epoch), id => id == node.Id);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "gone.txt")));

        world.RemoteTree(root).Purge(node);
        world.PublishChanged(root, node);
        await SettleAsync(world);

        Assert.DoesNotContain(world.Driver.Journal.Suppressions.Active(root.Id, world.Registry.Roots().Single().Epoch), id => id == node.Id);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "gone.txt")));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// While an update about a removed object cannot be checked against the remote, the root reads as pending with the
    /// reason, the changes Proton reports after it stay unread at the feed instead of gathering in memory behind the held
    /// batch, and once the remote can be read the update is dropped and the later changes are applied in order.
    /// </summary>
    [Fact]
    public async Task ChangesBehindAHeldUpdateAboutARemovedObjectWaitAtTheFeed()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("gone.txt", Content("gone", 1)), ("later.txt", Content("later", 1)));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt")!;
        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        await SettleAsync(world);

        world.Inspector(root).Unreadable = true;
        world.PublishChanged(root, node);
        var held = Assert.Single(await world.PassAsync());
        Assert.Equal(RootState.Pending, held.State);
        Assert.Contains("removed", held.Reason, StringComparison.Ordinal);
        world.WebEdit(root, "later.txt", Content("later", 2));
        world.WebEdit(root, "later.txt", Content("later", 3));
        var waiting = world.Events(root).PendingBatches;
        Assert.Equal(RootState.Pending, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(RootState.Pending, Assert.Single(await world.PassAsync()).State);

        Assert.True(waiting >= 2, $"{waiting} batches reported");
        Assert.Equal(waiting, world.Events(root).PendingBatches);

        world.Inspector(root).Unreadable = false;
        await SettleAsync(world);

        Assert.Equal(0, world.Events(root).PendingBatches);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "gone.txt")));
        Assert.Equal(Content("later", 3), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "later.txt"), Cancel));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// An update about a removed object that a batched read leaves out of its answer is held as an unreadable one is,
    /// with the root pending rather than failed, and dropped once the read answers for it.
    /// </summary>
    [Fact]
    public async Task AnUpdateLeftOutOfABatchedAnswerIsHeldAsUnreadable()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("gone.txt", Content("gone", 1)), ("kept.txt", Content("kept", 1)));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt")!;
        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        await SettleAsync(world);

        world.Inspector(root).OmitsFromBatch = id => id == node.Id;
        world.PublishChanged(root, node);
        var held = Assert.Single(await world.PassAsync());
        Assert.Equal(RootState.Pending, held.State);
        Assert.Contains("removed", held.Reason, StringComparison.Ordinal);

        world.Inspector(root).OmitsFromBatch = null;
        await SettleAsync(world);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "gone.txt")));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// A stop reaches the read that checks an update about a removed object against the remote. The engine stops waiting
    /// for its reading of the feed at a stop without ending it, so a read Proton leaves hanging would otherwise run on
    /// into the service's shutdown until the request times out; the update it was checking is never passed on unchecked.
    /// </summary>
    [Fact]
    public async Task AStopEndsAHangingCheckOfAnUpdateAboutARemovedObject()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("gone.txt", Content("gone", 1)), ("kept.txt", Content("kept", 1)));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt")!;
        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        await SettleAsync(world);

        var inspector = world.Inspector(root);
        using var released = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inspector.StallReleased = released.Token;
        inspector.BeforeNodeAnswer = id =>
        {
            if (id == node.Id)
            {
                asked.TrySetResult();
            }
        };
        inspector.StallsFor = id => id == node.Id;
        world.PublishChanged(root, node);

        await StopDuringTheReadAsync(world, inspector, asked.Task, released);

        inspector.StallsFor = null;
        await SettleAsync(world);
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "gone.txt")));
        Assert.Equal(0, world.Events(root).PendingBatches);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>
    /// Starts a pass, stops it once the remote read has been asked, and requires the hanging read itself to be ended by
    /// the stop within thirty seconds. The read is released only afterwards, so a read the stop never reached fails the
    /// test rather than hanging it.
    /// </summary>
    internal static async Task StopDuringTheReadAsync(DriverWorld world, SyntheticRemoteInspector inspector, Task asked, CancellationTokenSource released)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var pass = world.Driver!.PassAsync(maxEnginePasses: 40, stop.Token);
        await asked.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
        await stop.CancelAsync();
        var reached = await Task.WhenAny(inspector.StallEndedByItsToken, Task.Delay(TimeSpan.FromSeconds(30), Cancel));
        await released.CancelAsync();
        try
        {
            await pass;
        }
        catch (OperationCanceledException)
        {
        }

        Assert.Same(inspector.StallEndedByItsToken, reached);
    }

    /// <summary>
    /// Suppressions no filter reads again, those of a root no longer registered and those of a root's earlier epoch, end
    /// when the service starts, so compaction can delete them; the root's current suppressions stay.
    /// </summary>
    [Fact]
    public async Task SuppressionsOfRemovedRootsAndEarlierEpochsEndAtStart()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("gone.txt", Content("gone", 1)), ("kept.txt", Content("kept", 1)));
        var node = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt")!;
        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        await SettleAsync(world);
        var epoch = world.Registry.Roots().Single().Epoch;
        var at = world.Driver!.Time.GetUtcNow();
        world.Driver.Journal.Suppressions.Record(root.Id, "an-earlier-epoch", "earlier", at);
        world.Driver.Journal.Suppressions.Record(root.Id + 1000, "a-removed-root", "removed", at);

        await world.RestartDriverAsync();

        Assert.Equal(node.Id, Assert.Single(world.Driver!.Journal.Suppressions.Active(root.Id, epoch)));
        Assert.Empty(world.Driver.Journal.Suppressions.Active(root.Id, "an-earlier-epoch"));
        Assert.Empty(world.Driver.Journal.Suppressions.Active(root.Id + 1000, "a-removed-root"));
    }

    private static async Task<RegisteredRoot> SyncedAsync(DriverWorld world, params (string Path, byte[] Content)[] files)
    {
        // The worst case for stale evidence: the service still serves a trashed node to anyone holding its identity.
        world.RemoteClientReady += client => client.ServesTrashedNodes = true;
        return await DriverSteps.SyncedAsync(world, files);
    }
}
