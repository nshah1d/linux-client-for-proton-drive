using DriveLinux.Local;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A root's status read while a pass of it runs says the pass is running and when it began, so the previous pass's up to
/// date state is never taken for the root's state during an upload; between passes it says nothing of the kind.
/// </summary>
public sealed class StatusDuringPassTests
{
    /// <summary>
    /// Every registered root is in status from the start, pending until its first pass decides its state, and marked as
    /// being passed while that first pass runs; no root is ever missing from status because it has not been passed yet.
    /// </summary>
    [Fact]
    public async Task EveryRegisteredRootIsInStatusBeforeItsFirstPassEnds()
    {
        await using var world = new DriverWorld();
        world.Register("r");
        world.Write("r", "up.bin", Content("up", 1, 256 * 1024));
        await world.StartDriverAsync();
        var before = Assert.Single(world.Driver!.LatestStatuses());
        Assert.Equal((RootState.Pending, (DateTimeOffset?)null), (before.State, before.PassingSince));

        RootStatus? during = null;
        world.CrashWhen = point =>
        {
            if (during is null && point == "remote:create-file:writing:up.bin")
            {
                during = Assert.Single(world.Driver!.LatestStatuses());
            }

            return false;
        };
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.NotNull(during);
        Assert.Equal(RootState.Pending, during.State);
        Assert.NotNull(during.PassingSince);
        Assert.Equal(RootState.UpToDate, Assert.Single(world.Driver!.LatestStatuses()).State);
    }

    [Fact]
    public async Task StatusReadDuringAnUploadSaysAPassIsRunning()
    {
        await using var world = new DriverWorld();
        world.Register("r");
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Null(Assert.Single(world.Driver!.LatestStatuses()).PassingSince);

        RootStatus? during = null;
        world.CrashWhen = point =>
        {
            if (during is null && point == "remote:create-file:writing:up.bin")
            {
                during = Assert.Single(world.Driver!.LatestStatuses());
            }

            return false;
        };
        world.Write("r", "up.bin", Content("up", 1, 256 * 1024));
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.NotNull(during);
        Assert.Equal(RootState.UpToDate, during.State);
        Assert.NotNull(during.PassingSince);
        Assert.Null(Assert.Single(world.Driver!.LatestStatuses()).PassingSince);
    }

    /// <summary>
    /// A local save made while a pass reads Proton whole waits until that read ends, and status read meanwhile says from
    /// when it has waited; once the pass has sent it, status says nothing waits.
    /// </summary>
    [Fact]
    public async Task ASaveHeldBehindAWholeReadShowsInStatusFromWhenItWaits()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.Null(Assert.Single(world.Driver!.LatestStatuses()).LocalChangesWaitingSince);

        RootStatus? during = null;
        var saved = DateTimeOffset.MinValue;
        world.CrashWhen = point =>
        {
            if (saved == DateTimeOffset.MinValue && point.StartsWith("remote:enumerate:before:", StringComparison.Ordinal))
            {
                saved = DateTimeOffset.UtcNow;
                world.Write("r", "saved.md", Content("saved", 1));
                Thread.Sleep(ReadAfter);
                during = StatusOnceStamped(world.Driver!);
            }

            return false;
        };
        world.Driver!.Admit("reconcile", root.Id, "reconcile-reads-whole", "{}", "test", expectedGeneration: null);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.NotNull(during);
        Assert.NotNull(during.PassingSince);
        Assert.InRange(during.LocalChangesWaitingSince!.Value, saved, saved + StampTolerance);
        Assert.Null(Assert.Single(world.Driver!.LatestStatuses()).LocalChangesWaitingSince);
    }

    /// <summary>
    /// Saves that each reach Proton in the pass after them leave nothing waiting: each is stamped from its own moment, and
    /// the pass that sends it clears the stamp, so a root that keeps up never shows a wait older than its last change.
    /// </summary>
    [Fact]
    public async Task SavesThatEachReachProtonLeaveNothingWaiting()
    {
        await using var world = new DriverWorld();
        world.Register("r");
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        for (var save = 0; save < 3; save++)
        {
            var saved = DateTimeOffset.UtcNow;
            world.Write("r", $"note-{save}.md", Content($"note-{save}", 1));
            var stamped = StatusOnceStamped(world.Driver!);
            Assert.NotNull(stamped);
            Assert.InRange(stamped.LocalChangesWaitingSince!.Value, saved, saved + StampWithin);

            Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
            Assert.Null(Assert.Single(world.Driver!.LatestStatuses()).LocalChangesWaitingSince);
        }
    }

    /// <summary>How long the driver's check outside the pass may take to stamp a change waiting in a watcher's queue.</summary>
    private static readonly TimeSpan StampWithin = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long after a save its stamp may fall: the driver checks every second, with room for a loaded machine. Status is
    /// read only after <see cref="ReadAfter"/>, which is longer, so a stamp made when status is read falls outside it.
    /// </summary>
    private static readonly TimeSpan StampTolerance = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan ReadAfter = TimeSpan.FromSeconds(4);

    /// <summary>The root's status once it names a waiting local change, or null when none is stamped within <see cref="StampWithin"/>.</summary>
    private static RootStatus? StatusOnceStamped(SyncDriver driver)
    {
        var deadline = DateTimeOffset.UtcNow + StampWithin;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (Assert.Single(driver.LatestStatuses()) is { LocalChangesWaitingSince: not null } status)
            {
                return status;
            }

            Thread.Sleep(50);
        }

        return null;
    }

    /// <summary>
    /// Status and admission never wait on a root's watcher: with the watcher's lock held, as a drain placing watches over a
    /// large new subtree holds it for as long as the walk takes, the status is read and a pause admitted at once.
    /// </summary>
    [Fact]
    public async Task StatusAndAdmissionAnswerWhileTheWatcherIsBusy()
    {
        await using var world = new DriverWorld();
        world.Register("r");
        await world.StartDriverAsync();
        var rootId = Assert.Single(await world.PassAsync()).RootId;
        var watcherLock = WatcherLock(world.Driver!, rootId);
        using var holding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (watcherLock)
            {
                holding.Set();
                release.Wait(Cancel);
            }
        }, Cancel);
        holding.Wait(Cancel);
        try
        {
            var read = Task.Run(() => world.Driver!.LatestStatuses(), Cancel);
            var admitted = Task.Run(() => world.Driver!.Admit("pause", rootId, "pause-while-busy", "{}", "test", expectedGeneration: null), Cancel);
            var both = Task.WhenAll(read, admitted);
            Assert.Same(both, await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(5), Cancel)));
            Assert.Equal(rootId, Assert.Single(await read).RootId);
        }
        finally
        {
            release.Set();
            await holder;
        }
    }

    /// <summary>The lock a root's watcher holds while it drains its queue or places its watches.</summary>
    private static object WatcherLock(SyncDriver driver, int rootId)
    {
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var roots = (System.Collections.IDictionary)typeof(SyncDriver).GetField("_roots", Private)!.GetValue(driver)!;
        var runtime = roots[rootId]!;
        var watcher = (InotifyEventLog)runtime.GetType().GetProperty("LocalEvents")!.GetValue(runtime)!;
        return typeof(InotifyEventLog).GetField("_gate", Private)!.GetValue(watcher)!;
    }
}
