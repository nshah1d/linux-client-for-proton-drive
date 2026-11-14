using System.Reflection;
using Proton.Drive.Sdk.Sync.Adapter;
using Proton.Drive.Sdk.Sync.DataAccess;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Threading;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// Each engine store has one connection, which its scheduler's thread uses while the client's own threads ask about the
/// store, so every question from outside the engine's units is answered on that scheduler. A store the engine has faulted
/// refuses every later transaction, and fails its own root alone.
/// </summary>
public sealed class EngineStoreSchedulingTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    public static TheoryData<string, string> Reads => new()
    {
        { "local", "knows-local-object" },
        { "local", "remote-identity-of-local" },
        { "engine", "remote-identity-of-local" },
        { "remote", "remote-identity-of-local" },
        { "remote", "local-identity-of-remote" },
        { "engine", "local-identity-of-remote" },
        { "local", "local-identity-of-remote" },
        { "remote", "remote-object" },
        { "local", "holds-node" },
        { "remote", "holds-node" },
        { "engine", "holds-node" },
        { "remote", "property-keys" },
        { "remote", "property-get" },
        { "remote", "property-set" },
    };

    /// <summary>A question about a store waits while its scheduler runs a unit, and is answered once the unit ends.</summary>
    [Theory]
    [MemberData(nameof(Reads))]
    public async Task AQuestionAboutAStoreWaitsForTheWorkOnItsScheduler(string store, string read)
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var host = HostOf(world.Driver!, root.Id);
        var local = (await world.Driver!.LocalClient(root.Id).GetInfoAsync(NodeInfo<long>.File().WithPath("a.txt").WithName("a.txt"), Cancel)).Id;
        var remote = world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "a.txt")!.Id;
        var volume = RemoteVolume(world.Driver!, root.Id);
        Assert.Equal(remote, host.RemoteIdentityOfLocal(local, LocalCommitReceipts.LocalVolumeId));
        Assert.Equal(local, host.LocalIdentityOfRemote(remote, volume));
        Action question = read switch
        {
            "knows-local-object" => () => host.KnowsLocalObject(local, LocalCommitReceipts.LocalVolumeId),
            "remote-identity-of-local" => () => host.RemoteIdentityOfLocal(local, LocalCommitReceipts.LocalVolumeId),
            "local-identity-of-remote" => () => host.LocalIdentityOfRemote(remote, volume),
            "remote-object" => () => host.RemoteObject(remote, volume),
            "holds-node" => () => host.HoldsNode(long.MinValue),
            "property-keys" => () => host.RemoteProperties.GetKeys(),
            "property-get" => () => host.RemoteProperties.Get<string>("a key"),
            "property-set" => () => host.RemoteProperties.Set("a key", "a value"),
            _ => throw new ArgumentOutOfRangeException(nameof(read)),
        };

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unit = SchedulerOf(host, store).Schedule(async () =>
        {
            entered.SetResult();
            await release.Task.ConfigureAwait(false);
            return true;
        });
        await entered.Task.WaitAsync(TimeSpan.FromMinutes(1), Cancel);
        var asking = Task.Run(question, Cancel);
        await Task.Delay(TimeSpan.FromMilliseconds(500), Cancel);
        var answeredBesideTheUnit = asking.IsCompleted;
        release.SetResult();

        await asking.WaitAsync(TimeSpan.FromMinutes(1), Cancel);
        await unit;
        Assert.False(answeredBesideTheUnit);
    }

    /// <summary>
    /// The verifier's question about a remote folder's children, which it asks beside the engine's runs, waits while the
    /// remote store's scheduler runs a unit, and is answered, with the folder's children, once the unit ends.
    /// </summary>
    [Fact]
    public async Task TheVerifiersQuestionAboutAFoldersChildrenWaitsForTheWorkOnItsScheduler()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var host = HostOf(world.Driver!, root.Id);
        var tree = world.RemoteTree(root);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unit = SchedulerOf(host, "remote").Schedule(async () =>
        {
            entered.SetResult();
            await release.Task.ConfigureAwait(false);
            return true;
        });
        await entered.Task.WaitAsync(TimeSpan.FromMinutes(1), Cancel);
        var asking = Task.Run(() => host.RemoteChildrenAsync(tree.Root.Id, RemoteVolume(world.Driver!, root.Id)), Cancel);
        await Task.Delay(TimeSpan.FromMilliseconds(500), Cancel);
        var answeredBesideTheUnit = asking.IsCompleted;
        release.SetResult();

        var children = await asking.WaitAsync(TimeSpan.FromMinutes(1), Cancel);
        await unit;
        Assert.False(answeredBesideTheUnit);
        Assert.Equal([new EngineRemoteChild(tree.FindPath(tree.Root, "a.txt")!.Id, "a.txt", IsDirectory: false, tree.FindPath(tree.Root, "a.txt")!.RevisionId)], children);
    }

    /// <summary>
    /// A question that fails on a store's scheduler raises at the caller and leaves the store working: a unit that throws
    /// would roll back the transaction it shares with the engine's work and fault the store, which the next pass would
    /// then have to close and open again. The store is read as unfaulted straight after the failure, and the same host
    /// still runs the root after the next pass, since a reopened root would pass as well.
    /// </summary>
    [Fact]
    public async Task AQuestionThatFailsLeavesItsStoreWorking()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var host = HostOf(world.Driver!, root.Id);

        host.RemoteProperties.Set("a key", "not a number");
        Assert.ThrowsAny<Exception>(() => host.RemoteProperties.Get<int>("a key"));
        Assert.Null(host.FaultedStore);

        world.Write("r", "later.txt", Content("later", 1));
        var status = Assert.Single(await world.PassAsync());
        Assert.True(status.State == RootState.UpToDate, $"{status.State}: {status.Reason}");
        Assert.Same(host, HostOf(world.Driver!, root.Id));
        Assert.Equal(Content("later", 1), world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "later.txt")?.Content);
    }

    /// <summary>
    /// A store the engine faults during a pass fails its root at that pass, with the fault as the reason, while every
    /// other root goes on; the next pass closes the root and opens it again, naming the store, and synchronises what
    /// waited, both the file written before the failing pass and the one written after it.
    /// </summary>
    [Theory]
    [InlineData("local")]
    [InlineData("remote")]
    [InlineData("engine")]
    public async Task AFaultedStoreFailsOnePassAndItsRootIsOpenedAgainForTheNext(string store)
    {
        await using var world = new DriverWorld { ToleratesUncleanStop = true };
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        world.LifecycleLog = lines.Enqueue;
        var faulted = world.Register("a");
        var other = world.Register("b");
        await world.StartDriverAsync();
        Assert.All(await world.PassAsync(), status => Assert.Equal(RootState.UpToDate, status.State));
        var host = HostOf(world.Driver!, faulted.Id);
        var database = (Database)typeof(EngineHost).GetField($"_{store}Database", Private)!.GetValue(host)!;
        world.Events(faulted).BeforeNextRead = () => typeof(Database).GetProperty(nameof(database.IsFaulty))!.SetValue(database, true);

        world.Write("a", "later1.txt", Content("a", 1));
        world.Write("b", "later1.txt", Content("b", 1));
        var first = await world.PassAsync();
        var failing = first.Single(status => status.RootId == faulted.Id);
        Assert.Equal(RootState.Failed, failing.State);
        Assert.Contains("faulty", failing.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RootState.UpToDate, first.Single(status => status.RootId == other.Id).State);

        world.Write("a", "later2.txt", Content("a", 2));
        var second = await world.PassAsync();
        var reopened = second.Single(status => status.RootId == faulted.Id);
        Assert.True(reopened.State == RootState.UpToDate, $"{reopened.State}: {reopened.Reason}");
        Assert.Equal(RootState.UpToDate, second.Single(status => status.RootId == other.Id).State);
        Assert.NotSame(host, HostOf(world.Driver!, faulted.Id));
        Assert.Null(HostOf(world.Driver!, faulted.Id).FaultedStore);
        Assert.Contains(lines, line => line.Contains(SyncDriver.FaultedStoreReopened, StringComparison.Ordinal) && line.Contains($"the {store} store", StringComparison.Ordinal));
        var remote = world.RemoteTree(faulted);
        Assert.Equal(Content("a", 1), remote.FindPath(remote.Root, "later1.txt")?.Content);
        Assert.Equal(Content("a", 2), remote.FindPath(remote.Root, "later2.txt")?.Content);
    }

    /// <summary>
    /// A store faulted between passes, as by the engine's own work after a run returns, is opened again before the next
    /// pass begins, so that pass synchronises the root rather than failing on it.
    /// </summary>
    [Fact]
    public async Task AStoreFaultedBetweenPassesIsOpenedAgainBeforeTheNext()
    {
        await using var world = new DriverWorld { ToleratesUncleanStop = true };
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        world.LifecycleLog = lines.Enqueue;
        var root = world.Register("a");
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var database = (Database)typeof(EngineHost).GetField("_engineDatabase", Private)!.GetValue(HostOf(world.Driver!, root.Id))!;
        typeof(Database).GetProperty(nameof(database.IsFaulty))!.SetValue(database, true);

        world.Write("a", "later.txt", Content("later", 1));
        var status = Assert.Single(await world.PassAsync());

        Assert.True(status.State == RootState.UpToDate, $"{status.State}: {status.Reason}");
        Assert.Contains(lines, line => line.Contains(SyncDriver.FaultedStoreReopened, StringComparison.Ordinal) && line.Contains("the engine store", StringComparison.Ordinal));
        var remote = world.RemoteTree(root);
        Assert.Equal(Content("later", 1), remote.FindPath(remote.Root, "later.txt")?.Content);
    }

    /// <summary>A root that does not stop cleanly fails its test, naming the stop, unless the test expects one.</summary>
    [Fact]
    public async Task AnUncleanStopFailsItsTest()
    {
        await using var world = new DriverWorld();
        var root = world.Register("a");
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var database = (Database)typeof(EngineHost).GetField("_engineDatabase", Private)!.GetValue(HostOf(world.Driver!, root.Id))!;
        typeof(Database).GetProperty(nameof(database.IsFaulty))!.SetValue(database, true);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(world.StopDriverAsync);

        Assert.Contains(SyncDriver.UncleanStop, failure.Message, StringComparison.Ordinal);
        await world.StartFromStateAsync(world.StateDirectory);
    }

    private static object RuntimeOf(SyncDriver driver, int rootId) =>
        ((System.Collections.IDictionary)typeof(SyncDriver).GetField("_roots", Private)!.GetValue(driver)!)[rootId]!;

    private static EngineHost HostOf(SyncDriver driver, int rootId)
    {
        var runtime = RuntimeOf(driver, rootId);
        return (EngineHost)runtime.GetType().GetProperty("Host")!.GetValue(runtime)!;
    }

    private static int RemoteVolume(SyncDriver driver, int rootId)
    {
        var runtime = RuntimeOf(driver, rootId);
        return ((RemoteReplica)runtime.GetType().GetProperty("Remote")!.GetValue(runtime)!).VolumeId;
    }

    private static IScheduler SchedulerOf(EngineHost host, string store) => store switch
    {
        "local" => ((GenericAdapter<long, long>)typeof(EngineHost).GetField("_localAdapter", Private)!.GetValue(host)!).SyncScheduler,
        "remote" => ((GenericAdapter<long, string>)typeof(EngineHost).GetField("_remoteAdapter", Private)!.GetValue(host)!).SyncScheduler,
        _ => (IScheduler)typeof(EngineHost).GetField("_engineScheduler", Private)!.GetValue(host)!,
    };
}
