using System.Reflection;
using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A file renamed where no watch could see it keeps its node on Proton, whatever its new name looks like: the engine reads
/// the rename from the folder's first listing, so a listing that left the file out would read as the file's deletion.
/// </summary>
public sealed class RenameAroundAStartTests
{
    private const string ExtendsNotes = "notes.md.bak";

    /// <summary>
    /// A file renamed while the service is stopped, to a name extending a sibling's, reaches Proton as a move of its node,
    /// with nothing trashed and no new node.
    /// </summary>
    [Fact]
    public async Task AFileRenamedWhileStoppedToANameExtendingASiblingKeepsItsNode()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var (root, node) = await SynchronisedAsync(world);

        var state = world.StateDirectory;
        await world.StopDriverAsync();
        File.Move(Path.Combine(world.RootPath("r"), "report.txt"), Path.Combine(world.RootPath("r"), ExtendsNotes));
        await world.StartFromStateAsync(state);
        await SettleAsync(world);

        AssertMovedAndKept(world, root, node);
    }

    /// <summary>
    /// A file renamed as the watches are placed again, whose rename the dropped queue never reports, does the same.
    /// </summary>
    [Fact]
    public async Task AFileRenamedAsTheWatchesArePlacedAgainKeepsItsNode()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var (root, node) = await SynchronisedAsync(world);

        File.Move(Path.Combine(world.RootPath("r"), "report.txt"), Path.Combine(world.RootPath("r"), ExtendsNotes));
        Watcher(world.Driver!, root.Id).RequestRebuild();
        await SettleAsync(world);

        AssertMovedAndKept(world, root, node);
    }

    /// <summary>
    /// A file moved aside while the service is stopped, and a new file written at its old name, end on Proton with each
    /// file's content, nothing trashed and the node kept beneath one of the two names, which the engine decides.
    /// </summary>
    [Fact]
    public async Task AFileMovedAsideAndReplacedWhileStoppedLosesNothing()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var (root, node) = await SynchronisedAsync(world);

        var state = world.StateDirectory;
        await world.StopDriverAsync();
        File.Move(Path.Combine(world.RootPath("r"), "report.txt"), Path.Combine(world.RootPath("r"), "report.txt.bak"));
        world.Write("r", "report.txt", Content("report", 2));
        await world.StartFromStateAsync(state);
        await SettleAsync(world);

        var tree = world.RemoteTree(root);
        var effects = world.RemoteEffects(root);
        Assert.Contains(node, new[] { tree.FindPath(tree.Root, "report.txt.bak")?.Id, tree.FindPath(tree.Root, "report.txt")?.Id });
        Assert.Equal(Content("report", 1), tree.FindPath(tree.Root, "report.txt.bak")?.Content);
        Assert.Equal(Content("report", 2), tree.FindPath(tree.Root, "report.txt")?.Content);
        Assert.DoesNotContain(effects, effect => effect.Operation is "trash" or "delete");
        Assert.Equal(world.LocalSnapshot("r"), tree.Snapshot());
    }

    /// <summary>
    /// A new file named as a save's temporary file, reported to the engine in the pass just before the watches are placed
    /// again, reaches Proton once, as one new node.
    /// </summary>
    [Fact]
    public async Task ANewFileWaitingForItsUploadAsTheWatchesArePlacedAgainReachesProtonOnce()
    {
        await using var world = new DriverWorld { RemoteEchoesOwnChanges = true };
        var (root, _) = await SynchronisedAsync(world);

        world.Write("r", ExtendsNotes, Content("copy", 1));
        await world.PassAsync();
        await Task.Delay(InotifyEventLog.Quiet + TimeSpan.FromMilliseconds(200), Cancel);
        await world.PassAsync();

        Watcher(world.Driver!, root.Id).RequestRebuild();
        await SettleAsync(world);
        await Task.Delay(TimeSpan.FromSeconds(4), Cancel);
        await SettleAsync(world);

        var tree = world.RemoteTree(root);
        var effects = world.RemoteEffects(root);
        Assert.Equal(Content("copy", 1), tree.FindPath(tree.Root, ExtendsNotes)?.Content);
        Assert.Single(effects, effect => effect.Operation == "create-file");
        Assert.DoesNotContain(effects, effect => effect.Operation is "trash" or "delete");
        Assert.Equal(world.LocalSnapshot("r"), tree.Snapshot());
    }

    /// <summary>
    /// The engine's local store answers whether it holds an object by the object's identity, under whatever name, and
    /// answers nothing where there is no store to read.
    /// </summary>
    [Fact]
    public async Task TheEnginesStoreAnswersForTheObjectsItHolds()
    {
        await using var world = new DriverWorld();
        var (root, _) = await SynchronisedAsync(world);
        var local = (await world.Driver!.LocalClient(root.Id).GetInfoAsync(NodeInfo<long>.File().WithPath("report.txt").WithName("report.txt"), Cancel)).Id;

        var store = Directory.GetFiles(world.StateDirectory, "LocalAdapter.sqlite", SearchOption.AllDirectories).Single();
        var names = new EngineKnownNames(store, LocalCommitReceipts.LocalVolumeId);
        Assert.True(names.HoldsObject(local));
        Assert.False(names.HoldsObject(local + 1));
        Assert.False(new EngineKnownNames(store, LocalCommitReceipts.LocalVolumeId + 1).HoldsObject(local));
        Assert.Null(new EngineKnownNames(Path.Combine(world.StateDirectory, "absent.sqlite"), LocalCommitReceipts.LocalVolumeId).HoldsObject(local));
    }

    private static async Task<(RegisteredRoot Root, string Node)> SynchronisedAsync(DriverWorld world)
    {
        var root = world.Register("r");
        world.Write("r", "notes.md", Content("notes", 1));
        world.Write("r", "report.txt", Content("report", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var tree = world.RemoteTree(root);
        var node = tree.FindPath(tree.Root, "report.txt")!.Id;
        world.RemoteEffects(root);
        return (root, node);
    }

    private static void AssertMovedAndKept(DriverWorld world, RegisteredRoot root, string node)
    {
        var tree = world.RemoteTree(root);
        var effects = world.RemoteEffects(root);
        Assert.Equal(node, tree.FindPath(tree.Root, ExtendsNotes)?.Id);
        Assert.Equal(Content("report", 1), tree.FindPath(tree.Root, ExtendsNotes)?.Content);
        Assert.DoesNotContain(effects, effect => effect.Operation is "trash" or "delete");
        Assert.Equal(world.LocalSnapshot("r"), tree.Snapshot());
    }

    /// <summary>Passes until a file held back for its writer has been reported and the echoes have come back.</summary>
    private static async Task SettleAsync(DriverWorld world)
    {
        await world.PassAsync();
        await Task.Delay(TimeSpan.FromSeconds(3), Cancel);
        await world.PassAsync();
        await world.PassAsync();
    }

    private static InotifyEventLog Watcher(SyncDriver driver, int rootId)
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        var roots = (System.Collections.IDictionary)typeof(SyncDriver).GetField("_roots", Private)!.GetValue(driver)!;
        var runtime = roots[rootId]!;
        return (InotifyEventLog)runtime.GetType().GetProperty("LocalEvents")!.GetValue(runtime)!;
    }
}
