using System.Globalization;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A root's lifecycle is one state machine across the journal, the registry, the runtime and the state directory. A
/// failure leaves no registration without a worker, a stop between any two steps leaves the next start one
/// deterministic thing to do, and a repeated request finds its operation settled rather than waiting for ever.
/// </summary>
public sealed class RootLifecycleRecoveryTests
{
    /// <summary>
    /// The remote listing fails while a root is being added. The addition is registered and its root runs, the failed
    /// comparison is reported with the root's status and nothing is synchronised, a repeated request finds the
    /// operation completed, and once the remote answers the root adopts the file both sides hold.
    /// </summary>
    [Fact]
    public async Task AdditionWhoseFirstComparisonFailsIsReportedAndAdoptsOnceTheRemoteAnswers()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("a", "same.txt", "same"u8.ToArray());
        var id = world.NextRootId();
        world.PrepareNextRemote("a", remote => remote.File(remote.Root, "same.txt", "same"u8.ToArray()));
        var failing = true;
        world.RemoteClient(id).FailListingPartway = (_, _) => failing ? FileSystemErrorCode.ServerError : null;
        var (_, digest) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel);

        var added = await world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel);
        var first = Assert.Single(await world.PassAsync());

        Assert.Equal(OperationState.Completed, added.State);
        var root = Assert.Single(world.Registry.Roots());
        Assert.Equal(id, root.Id);
        Assert.Equal(RootState.Failed, first.State);
        Assert.Contains("Couldn't compare this folder with Proton Drive before the first sync", first.Reason, StringComparison.Ordinal);
        Assert.Empty(world.RemoteEffects(root));
        var repeated = await world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel);
        Assert.Equal((added.OperationId, OperationState.Completed), (repeated.OperationId, repeated.State));

        failing = false;
        await SettleAsync(world);

        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation == "create-file");
        Assert.Equal(["same.txt"], world.LocalSnapshot("a").Keys);
        Assert.Equal(["same.txt"], world.RemoteTree(root).Root.Children.Select(child => child.Name));
    }

    /// <summary>
    /// A root that cannot be started once it is registered is withdrawn: nothing stays registered, the root is retired
    /// with the addition's operation and why, the operation is failed and a repeated request finds it so, and a new
    /// addition takes a new identifier and runs.
    /// </summary>
    [Fact]
    public async Task AdditionThatCannotStartItsRootIsWithdrawnAndSettled()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var id = world.NextRootId();
        world.PrepareNextRemote("a", _ => { });
        var occupied = Path.Combine(world.StateDirectory, "roots", id.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(Path.GetDirectoryName(occupied)!);
        File.WriteAllText(occupied, "a file where the root's state directory belongs");
        var (_, digest) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel);

        var added = await world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel);

        Assert.Equal(OperationState.Failed, added.State);
        Assert.Contains("Couldn't start syncing this folder, so it wasn't added", added.Result, StringComparison.Ordinal);
        Assert.Empty(world.Registry.Roots());
        var retired = Assert.Single(world.Driver.RetiredRoots());
        Assert.Equal((id, RetiredRoot.AddFailed, added.OperationId), (retired.Id, retired.Cause, retired.OperationId));
        Assert.True(Directory.Exists(retired.Archive));
        var repeated = await world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel);
        Assert.Equal((added.OperationId, OperationState.Failed), (repeated.OperationId, repeated.State));
        Assert.Empty(await world.PassAsync());

        File.Delete(occupied);
        Assert.Equal(id + 1, world.NextRootId());
        world.PrepareNextRemote("a", _ => { });
        var (_, again) = await world.Driver.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel);
        var readded = await world.Driver.AdmitAddRootAsync("add-a-again", "{}", "test", world.RootPath("a"), "remote-root-a", again, Cancel);

        Assert.Equal(OperationState.Completed, readded.State);
        Assert.Equal(id + 1, Assert.Single(world.Registry.Roots()).Id);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
    }

    /// <summary>
    /// A stop after an addition's root is registered, before or after it starts, leaves a registration the next start
    /// runs: the operation is completed from the registry, and the root's adoption, still pending, adopts the file both
    /// sides hold with no upload and no clash copy on either side.
    /// </summary>
    [Theory]
    [InlineData("add:registered")]
    [InlineData("add:started")]
    public async Task StopDuringAnAdditionCompletesItAtTheNextStart(string step)
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("a", "same.txt", "same"u8.ToArray());
        world.PrepareNextRemote("a", remote => remote.File(remote.Root, "same.txt", "same"u8.ToArray()));
        var (_, digest) = await world.Driver!.PlanAddRootAsync(world.RootPath("a"), "remote-root-a", Cancel);
        world.CrashWhen = point => point == $"step:{step}:after:";

        await Assert.ThrowsAsync<CrashedException>(() => world.Driver.AdmitAddRootAsync("add-a", "{}", "test", world.RootPath("a"), "remote-root-a", digest, Cancel));
        await world.RestartAfterCrashAsync();

        var root = Assert.Single(world.Registry.Roots());
        var added = world.Driver!.Journal.Operations.ByKey("add-a")!;
        Assert.Equal(OperationState.Completed, added.State);
        Assert.Equal(added.OperationId, root.AddedBy);
        await SettleAsync(world);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation == "create-file");
        Assert.Equal(["same.txt"], world.LocalSnapshot("a").Keys);
        Assert.Equal(["same.txt"], world.RemoteTree(root).Root.Children.Select(child => child.Name));
    }

    /// <summary>
    /// A stop at any point after a removal takes effect in the registry is completed at the next start: the root does
    /// not run, its state is archived, its waiting operations are cancelled, the removal is completed, and a file written
    /// into its folder afterwards is never uploaded.
    /// </summary>
    [Theory]
    [InlineData("remove:retired")]
    [InlineData("remove:cancelled")]
    [InlineData("remove:archived")]
    public async Task StopDuringARemovalCompletesItAtTheNextStart(string step)
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var root = await world.RegisterThroughDriverAsync("r", remote => remote.File(remote.Root, "remote.txt", "remote"u8.ToArray()));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var reconcile = world.Driver!.Admit("reconcile", root.Id, "reconcile-r", "{}", "test", expectedGeneration: null);
        var (_, digest) = world.Driver.PlanRemoveRoot(root.Id);
        world.CrashWhen = point => point == $"step:{step}:after:";

        await Assert.ThrowsAsync<CrashedException>(() => world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", digest, Cancel));
        await world.RestartAfterCrashAsync();
        world.Write("r", "after.txt", "written after the removal"u8.ToArray());

        Assert.Empty(world.Registry.Roots());
        Assert.Empty(await world.PassAsync());
        var retired = Assert.Single(world.Driver!.RetiredRoots());
        var removal = world.Driver.Journal.Operations.ByKey("remove-r")!;
        Assert.Equal((root.Id, removal.OperationId), (retired.Id, retired.OperationId));
        Assert.Equal(OperationState.Completed, removal.State);
        Assert.Equal(OperationState.Cancelled, world.Driver.Journal.Operations.Find(reconcile.OperationId)!.State);
        Assert.True(Directory.Exists(Path.Combine(world.StateDirectory, "retired", Path.GetFileName(retired.Archive))));
        Assert.False(Directory.Exists(Path.Combine(world.StateDirectory, "roots", root.Id.ToString(CultureInfo.InvariantCulture))));
        Assert.Null(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "after.txt"));
        var repeated = await world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", digest, Cancel);
        Assert.Equal((removal.OperationId, OperationState.Completed), (repeated.OperationId, repeated.State));
    }

    /// <summary>
    /// A stop after a removal has stopped the root's runtime and before the registry retires it changes nothing: the
    /// next start runs the root, the removal is failed as interrupted, and the root's waiting operations carry on.
    /// </summary>
    [Fact]
    public async Task StopBeforeARemovalTakesEffectLeavesTheRootRunning()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var root = await world.RegisterThroughDriverAsync("r", _ => { });
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        var reconcile = world.Driver!.Admit("reconcile", root.Id, "reconcile-r", "{}", "test", expectedGeneration: null);
        var (_, digest) = world.Driver.PlanRemoveRoot(root.Id);
        world.CrashWhen = point => point == "step:remove:stopped:after:";

        await Assert.ThrowsAsync<CrashedException>(() => world.Driver.AdmitRemoveRootAsync(root.Id, "remove-r", "{}", "test", digest, Cancel));
        await world.RestartAfterCrashAsync();

        Assert.Equal(root.Id, Assert.Single(world.Registry.Roots()).Id);
        Assert.Empty(world.Driver!.RetiredRoots());
        var removal = world.Driver.Journal.Operations.ByKey("remove-r")!;
        Assert.Equal(OperationState.Failed, removal.State);
        Assert.StartsWith("interrupted", removal.Result, StringComparison.Ordinal);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Equal(OperationState.Completed, world.Driver.Journal.Operations.Find(reconcile.OperationId)!.State);
    }

    /// <summary>
    /// A stop after a rebinding takes effect in the registry is completed at the next start: the operation is completed,
    /// the root runs on its new storage, and the new storage is adopted with nothing removed on either side.
    /// </summary>
    [Fact]
    public async Task StopDuringARebindingCompletesItAtTheNextStart()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        var root = await world.RegisterThroughDriverAsync("r", remote => remote.File(remote.Root, "same.txt", "same"u8.ToArray()));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        world.Write("r2", "same.txt", "same"u8.ToArray());
        var (_, digest) = world.Driver!.PlanRebind(root.Id, world.RootPath("r2"));
        var payload = new System.Text.Json.Nodes.JsonObject { ["path"] = world.RootPath("r2") }.ToJsonString();
        world.CrashWhen = point => point == "step:rebind:bound:after:";

        await Assert.ThrowsAsync<CrashedException>(() => world.Driver.AdmitRebindAsync(root.Id, "rebind-r", payload, "test", world.RootPath("r2"), digest, Cancel));
        await world.RestartAfterCrashAsync();

        var rebound = Assert.Single(world.Registry.Roots());
        Assert.Equal(world.RootPath("r2"), rebound.Binding.Path);
        Assert.Equal(OperationState.Completed, world.Driver!.Journal.Operations.ByKey("rebind-r")!.State);
        await SettleAsync(world);
        Assert.DoesNotContain(world.RemoteEffects(root), effect => effect.Operation is "create-file" or "delete" or "trash");
        Assert.Equal(["same.txt"], world.LocalSnapshot("r2").Keys);
        Assert.Equal(["same.txt"], world.RemoteTree(root).Root.Children.Select(child => child.Name));
    }

    /// <summary>
    /// A registered root whose runtime cannot be started is reported failed with the reason while every other root runs,
    /// can be planned for removal, and starts at the next pass once the cause is gone.
    /// </summary>
    [Fact]
    public async Task RootThatCannotStartIsReportedAndRetriedWhileOthersRun()
    {
        await using var world = new DriverWorld();
        var first = world.Register("a");
        var second = world.Register("b");
        await world.StartDriverAsync();
        world.RemoteTree(second).File(world.RemoteTree(second).Root, "b.txt", "b"u8.ToArray());
        await SettleAsync(world);
        await world.StopDriverAsync();
        var state = Path.Combine(world.StateDirectory, "roots", second.Id.ToString(CultureInfo.InvariantCulture));
        Directory.Move(state, state + ".aside");
        File.WriteAllText(state, "a file where the root's state directory belongs");

        await world.StartFromStateAsync(world.StateDirectory);
        var statuses = await world.PassAsync();

        Assert.Equal(RootState.UpToDate, statuses.Single(status => status.RootId == first.Id).State);
        var failing = statuses.Single(status => status.RootId == second.Id);
        Assert.Equal(RootState.Failed, failing.State);
        Assert.Contains("Couldn't start syncing this folder. Sync will try again", failing.Reason, StringComparison.Ordinal);
        var (plan, _) = world.Driver!.PlanRemoveRoot(second.Id);
        Assert.NotNull(plan["recovery_entries_unread"]);

        File.Delete(state);
        Directory.Move(state + ".aside", state);
        world.Write("b", "later.txt", "later"u8.ToArray());
        await SettleAsync(world);

        Assert.All(world.Driver.LatestStatuses(), status => Assert.Equal(RootState.UpToDate, status.State));
        Assert.NotNull(world.RemoteTree(second).FindPath(world.RemoteTree(second).Root, "later.txt"));
    }

    /// <summary>
    /// A root whose engine store has faulted, as one does after a transaction the engine rolled back, refuses the stop's
    /// last transaction, and the stop still closes every store of both roots, the journal and the registry, leaving no
    /// file under the state directory open; the root that did not stop cleanly is reported, not raised past the other,
    /// and it starts again from its stores and synchronises.
    /// </summary>
    [Fact]
    public async Task AFaultedStoreAtTheStopIsReportedAndLeavesNothingOpen()
    {
        await using var world = new DriverWorld { ToleratesUncleanStop = true };
        var faulted = world.Register("a");
        world.Register("b");
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        world.LifecycleLog = lines.Enqueue;
        await world.StartDriverAsync();
        await SettleAsync(world);
        FaultEngineStore(world.Driver!, faulted.Id);

        await world.StopDriverAsync();

        Assert.Contains(lines, line => line.StartsWith($"root {faulted.Id} ", StringComparison.Ordinal) && line.Contains(SyncDriver.UncleanStop, StringComparison.Ordinal));
        Assert.Empty(OpenFilesUnder(world.StateDirectory));
        await world.StartFromStateAsync(world.StateDirectory);
        world.Write("a", "later.txt", "later"u8.ToArray());
        await SettleAsync(world);
        Assert.NotNull(world.RemoteTree(faulted).FindPath(world.RemoteTree(faulted).Root, "later.txt"));
    }

    /// <summary>Marks a root's engine store faulted, as the engine's database marks itself after a rolled-back transaction.</summary>
    private static void FaultEngineStore(SyncDriver driver, int rootId)
    {
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var roots = (System.Collections.IDictionary)typeof(SyncDriver).GetField("_roots", Private)!.GetValue(driver)!;
        var runtime = roots[rootId]!;
        var host = (EngineHost)runtime.GetType().GetProperty("Host")!.GetValue(runtime)!;
        var store = (Proton.Drive.Sdk.Sync.DataAccess.Database)typeof(EngineHost).GetField("_engineDatabase", Private)!.GetValue(host)!;
        typeof(Proton.Drive.Sdk.Sync.DataAccess.Database).GetProperty(nameof(store.IsFaulty))!.SetValue(store, true);
        Assert.True(store.IsFaulty);
    }

    /// <summary>
    /// The files under a directory this process holds open, read from its descriptors. Other tests open and close their
    /// own while the list is read, so a descriptor gone before its target is read is passed over.
    /// </summary>
    private static List<string> OpenFilesUnder(string directory)
    {
        var open = new List<string>();
        foreach (var descriptor in new DirectoryInfo("/proc/self/fd").EnumerateFileSystemInfos())
        {
            try
            {
                if (descriptor.LinkTarget is { } target && target.StartsWith(directory + "/", StringComparison.Ordinal))
                {
                    open.Add(target);
                }
            }
            catch (IOException)
            {
                // Closed since the directory was read.
            }
        }

        return open;
    }

    /// <summary>Runs passes until every root is up to date and no adoption is held, within a bound.</summary>
    private static async Task SettleAsync(DriverWorld world)
    {
        for (var pass = 0; pass < 8; pass++)
        {
            var statuses = await world.PassAsync();
            if (statuses.All(status => status.State == RootState.UpToDate) && world.Registry.Roots().All(root => world.Registry.AdoptionHolds(root.Id).Count == 0 && !world.Registry.AdoptionPending(root.Id)))
            {
                return;
            }
        }

        Assert.Fail("The roots did not settle within eight passes");
    }
}
