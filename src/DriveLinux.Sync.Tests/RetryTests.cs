using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.DriverSteps;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Intent that cannot be recorded allows no effect, a failing item is retried
/// with backoff or shown as failing rather than dropped or spun on, dependent work keeps its order across retries, and a
/// root deliberately emptied empties its remote folder.
/// </summary>
public sealed class RetryTests
{
    /// <summary>
    /// While the journal cannot record intent, no upload, download or removal it would have
    /// recorded happens, and each happens exactly once after the journal recovers.
    /// </summary>
    [Fact]
    public async Task NothingHappensWhileIntentCannotBeRecorded()
    {
        await using var world = new DriverWorld();
        var root = await SyncedAsync(world, ("gone.txt", Content("gone", 1)), ("kept.txt", Content("kept", 1)));
        var failing = true;
        world.Driver!.Journal.WriteFault = () => failing;

        world.Write("r", "new.txt", Content("new", 1));
        File.Delete(Path.Combine(world.RootPath("r"), "gone.txt"));
        world.WebAdd(root, "web.txt", Content("web", 1));

        // The fault lasts only until each of the three changes has been refused, in runs of two engine passes, so none is
        // refused more than the few times that takes. Every refusal multiplies the engine's delay before it tries the item again, from five
        // seconds towards thirty minutes for a remote item (Proton.Drive.Shared/RateLimiter.cs in the retained engine),
        // and a fault lasting a whole run refuses an item as often as the run's length allows, so on a loaded machine its
        // next try can fall beyond the passes given here. A new file waits four seconds before its upload is tried.
        string[] changes = ["new.txt", "gone.txt", "web.txt"];
        var refused = new HashSet<string>(StringComparer.Ordinal);
        for (var run = 0; run < 20 && refused.Count < changes.Length; run++)
        {
            refused.UnionWith(Assert.Single(await world.Driver.PassAsync(maxEnginePasses: 2, Cancel)).Failures.Select(failure => failure.Path).Intersect(changes));
        }

        Assert.Equal(changes.Order(StringComparer.Ordinal), refused.Order(StringComparer.Ordinal));
        Assert.Empty(world.RemoteEffects(root));
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "web.txt")));
        Assert.NotNull(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "gone.txt"));

        failing = false;
        await SettleAsync(world);

        AssertSettled(world, root);
        var effects = world.RemoteEffects(root);
        Assert.Single(effects, effect => effect == ("create-file", "new.txt"));
        Assert.Single(effects, effect => effect.Operation == "trash");
        Assert.Equal(Content("web", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "web.txt"), Cancel));
    }

    /// <summary>A temporary failure is retried with backoff until it succeeds, once.</summary>
    [Fact]
    public async Task TemporaryFailureIsRetriedUntilItSucceedsOnce()
    {
        await using var world = new DriverWorld();
        var attempts = 0;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
            operation == "create-file" && path == "flaky.txt" && ++attempts <= 2 ? FileSystemErrorCode.ServerError : null;
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.Write("r", "flaky.txt", Content("flaky", 1));
        await SettleAsync(world, passes: 6);

        AssertSettled(world, root);
        Assert.Equal(3, attempts);
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "flaky.txt"));
        Assert.Empty(Assert.Single(await world.PassAsync()).Failures);
    }

    /// <summary>
    /// A failure that never clears leaves the item visibly failing, everything else synchronised,
    /// and the engine trying it with backoff rather than on every pass.
    /// </summary>
    [Fact]
    public async Task PermanentFailureStaysVisibleWithoutStoppingTheRestOrSpinning()
    {
        await using var world = new DriverWorld();
        var attempts = 0;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
            operation == "create-file" && path == "too-big.bin" && ++attempts > 0 ? FileSystemErrorCode.FreeSpaceExceeded : null;
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.Write("r", "too-big.bin", Content("big", 1));
        world.Write("r", "fine.txt", Content("fine", 1));
        RootStatus? status = null;
        for (var pass = 0; pass < 2; pass++)
        {
            status = Assert.Single(await world.PassAsync());
        }

        var failure = Assert.Single(status!.Failures);
        Assert.Equal(("too-big.bin", FileSystemErrorCode.FreeSpaceExceeded), (failure.Path, failure.Code));
        Assert.NotNull(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "fine.txt"));
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "too-big.bin"));
        Assert.InRange(attempts, 1, 12);
    }

    /// <summary>A folder whose creation fails is retried before anything inside it is sent.</summary>
    [Fact]
    public async Task ChildWaitsForItsFailedParentAcrossRetries()
    {
        await using var world = new DriverWorld();
        var attempts = 0;
        var childBeforeParent = false;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
        {
            if (operation == "create-file" && path == "dir/child.txt" && attempts <= 2)
            {
                childBeforeParent = true;
            }

            return operation == "create-folder" && path == "dir" && ++attempts <= 2 ? FileSystemErrorCode.ServerError : null;
        };
        var root = await SyncedAsync(world, ("kept.txt", Content("kept", 1)));

        world.Write("r", "dir/child.txt", Content("child", 1));
        await SettleAsync(world, passes: 6);

        AssertSettled(world, root);
        Assert.False(childBeforeParent);
        Assert.Single(world.RemoteEffects(root), effect => effect == ("create-file", "dir/child.txt"));
    }

    /// <summary>A rename followed by a deletion, with the rename failing first, ends deleted once.</summary>
    [Fact]
    public async Task RenameThenDeletionWithAFailingRenameEndsDeleted()
    {
        await using var world = new DriverWorld();
        var renames = 0;
        world.RemoteClientReady += client => client.FailBeforeCommit = (operation, path) =>
            operation == "move" && ++renames <= 2 ? FileSystemErrorCode.ServerError : null;
        var root = await SyncedAsync(world, ("a.txt", Content("a", 1)), ("kept.txt", Content("kept", 1)));

        File.Move(Path.Combine(world.RootPath("r"), "a.txt"), Path.Combine(world.RootPath("r"), "b.txt"));
        await world.PassAsync();
        File.Delete(Path.Combine(world.RootPath("r"), "b.txt"));
        await SettleAsync(world, passes: 6);

        AssertSettled(world, root);
        Assert.Equal(["kept.txt"], world.RemoteTree(root).Snapshot().Keys);
    }

    /// <summary>A root emptied on purpose, on storage that is still proved, empties its remote folder.</summary>
    [Fact]
    public async Task RootEmptiedOnPurposeEmptiesItsRemoteFolder()
    {
        await using var world = new DriverWorld();
        var files = Enumerable.Range(0, 30).Select(index => ($"dir{index % 3}/f{index}.txt", Content($"f{index}", 1, 64))).ToArray();
        var root = await SyncedAsync(world, files);

        foreach (var entry in Directory.EnumerateFileSystemEntries(world.RootPath("r")))
        {
            if (Path.GetFileName(entry) == DriveLinux.Local.RecoveryArea.FolderName)
            {
                continue;
            }

            if (Directory.Exists(entry))
            {
                Directory.Delete(entry, recursive: true);
            }
            else
            {
                File.Delete(entry);
            }
        }

        await SettleAsync(world);

        Assert.Empty(world.RemoteTree(root).Snapshot());
        Assert.Empty(world.LocalSnapshot("r"));
        Assert.Equal(30, world.RemoteClient(root).Trash.Count(path => path.EndsWith(".txt", StringComparison.Ordinal)));
    }

    private static void AssertSettled(DriverWorld world, RegisteredRoot root)
    {
        var remote = world.RemoteTree(root).Snapshot();
        Assert.Equal(world.LocalSnapshot("r"), remote);
        Assert.DoesNotContain(remote.Keys, path => path.Contains("(# ", StringComparison.Ordinal));
        Assert.DoesNotContain(world.Driver!.Journal.Attempts.All(root.Id), attempt => attempt.State is DriveLinux.Sync.AttemptState.Uncertain or DriveLinux.Sync.AttemptState.Dispatched);
    }
}
