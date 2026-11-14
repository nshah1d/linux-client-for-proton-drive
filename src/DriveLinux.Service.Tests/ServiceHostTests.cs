using System.Text.Json.Nodes;
using DriveLinux.Local;
using DriveLinux.Service.Control;
using DriveLinux.Sync;
using DriveLinux.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The running service's loop over a real root and the synthetic remote: what starts a pass, how remote changes arrive,
/// control requests answered while passes run, and how a stop ends the loop, through a service that keeps running.
/// </summary>
public sealed class ServiceHostTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A local change starts a pass on the watcher's word alone, with the remote interval far away.</summary>
    [Fact]
    public async Task LocalChangeStartsAPass()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var service = Run(running, Timing(remoteInterval: Hour));

        await File.WriteAllTextAsync(Path.Combine(running.RootPath, "new.txt"), "new", Cancel);

        await Until(() => running.Tree.FindPath(running.Tree.Root, "new.txt") is not null);
    }

    /// <summary>A web change waits for the remote interval, and arrives once it has passed.</summary>
    [Fact]
    public async Task RemoteIntervalBringsWebChanges()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var service = Run(running, Timing(remoteInterval: TimeSpan.FromMilliseconds(300)));

        running.WebDelete("a.txt");

        await Until(() => !File.Exists(Path.Combine(running.RootPath, "a.txt")));
    }

    /// <summary>A reconcile admitted while every root is settled starts a pass without waiting for the interval, and settles.</summary>
    [Fact]
    public async Task AdmittedReconcileStartsAPass()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var service = Run(running, Timing(remoteInterval: Hour));
        await Task.Delay(300, Cancel);
        running.WebDelete("a.txt");
        await Task.Delay(300, Cancel);
        Assert.True(File.Exists(Path.Combine(running.RootPath, "a.txt")));

        var operation = running.Driver.Admit("reconcile", running.Root.Id, "reconcile-now", "{}", "test", expectedGeneration: null);

        await Until(() => running.Driver.Journal.Operations.Find(operation.OperationId)!.State == OperationState.Completed);
        Assert.False(File.Exists(Path.Combine(running.RootPath, "a.txt")));
    }

    /// <summary>
    /// Pause and resume through the socket while the service passes the root without pause: each is answered, takes
    /// effect, and the status read through the socket follows it.
    /// </summary>
    [Fact]
    public async Task ControlRequestsAreAnsweredWhilePassesRun()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var service = Run(running, Timing(remoteInterval: TimeSpan.Zero));
        await using var server = new ControlServer(place.Socket("control"), new DriverControl(running.Driver), new Redactor(), Owner());
        server.Start();
        var rootId = running.Root.Id;

        var paused = await SendAsync(place, "pause", new JsonObject { ["root_id"] = rootId }, "pause-1");
        await Until(() => running.Driver.LatestStatuses().Single().State == RootState.Paused);
        var resumed = await SendAsync(place, "resume", new JsonObject { ["root_id"] = rootId }, "resume-1");
        await Until(() => running.Driver.LatestStatuses().Single().State == RootState.UpToDate);
        var status = await SendAsync(place, "status", arguments: null, key: null);

        Assert.Equal("completed", paused.Result!["state"]!.GetValue<string>());
        Assert.Equal("completed", resumed.Result!["state"]!.GetValue<string>());
        Assert.Equal(ResultClass.Completed, status.Class);
        Assert.Equal("up_to_date", status.Result![0]!["state"]!.GetValue<string>());
    }

    /// <summary>A stop ends the loop promptly, and the next service continues from the journal with nothing lost.</summary>
    [Fact]
    public async Task StopEndsTheLoopAndTheNextServiceContinues()
    {
        using var place = new Place();
        var running = await RunningDriver.StartAsync(place);
        var service = Run(running, Timing(remoteInterval: Hour));
        await Task.Delay(300, Cancel);

        var stopped = service.StopAsync();
        Assert.Same(stopped, await Task.WhenAny(stopped, Task.Delay(TimeSpan.FromSeconds(10), Cancel)));
        await service.DisposeAsync();
        await File.WriteAllTextAsync(Path.Combine(running.RootPath, "while-stopped.txt"), "kept", Cancel);
        running = await running.RestartAsync();
        await using (running)
        await using (Run(running, Timing(remoteInterval: Hour)))
        {
            await Until(() => running.Tree.FindPath(running.Tree.Root, "while-stopped.txt") is not null);
        }
    }

    /// <summary>
    /// A write through a memory mapping raises no event, so only the service's periodic verification read finds it: with
    /// the remote interval an hour away, the changed bytes still reach the remote once a verification interval passes.
    /// </summary>
    [Fact]
    public async Task VerificationReadFindsAWriteNoEventReported()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var path = Path.Combine(running.RootPath, "a.txt");
        await using var service = Run(running, Timing(remoteInterval: Hour) with { LocalVerification = TimeSpan.FromMilliseconds(500) });
        await Task.Delay(300, Cancel);

        // The mapping stays open until the change has arrived: closing a file opened for writing raises a close-write
        // event, which would let the watcher find the change without any verification read.
        using var mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite);
        using var view = mapping.CreateViewAccessor(0, 1);
        view.Write(0, (byte)'m');
        view.Flush();

        await Until(() => running.Tree.FindPath(running.Tree.Root, "a.txt")?.Content is [(byte)'m']);
    }

    /// <summary>
    /// A whole read is given at most a twentieth of the time: one that takes less than three minutes leaves the hourly
    /// interval as it is, and a longer one pushes the next twenty times its own duration away, however large the root.
    /// </summary>
    [Theory]
    [InlineData(10, 60)]
    [InlineData(180, 60)]
    [InlineData(270, 90)]
    [InlineData(2700, 900)]
    public void AWholeReadTakesAtMostATwentiethOfTheTime(int tookSeconds, int expectedMinutes)
    {
        var began = new DateTimeOffset(2026, 10, 19, 0, 0, 0, TimeSpan.Zero);

        var next = ServiceHost.NextVerification(began, TimeSpan.FromSeconds(tookSeconds), Hour);

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), next - began);
    }

    /// <summary>
    /// A change Proton's feed never reported reaches the root through the service's walk, handed over once a pass has ended
    /// since the walk found it, and no whole read of the remote folder is delivered for it.
    /// </summary>
    [Fact]
    public async Task TheServicesWalkBringsAChangeTheFeedNeverReportedWithoutAWholeRead()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        running.Tree.File(running.Tree.Root, "unreported.txt", "silent"u8.ToArray());
        var delivered = running.Events.WholeReadsDelivered;

        // Readings that cannot be read cost each turn of the walk the pacer's fallback pause.
        var pacer = new PressurePacer(new PressurePacerOptions(10, 10, 1, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), Path.Combine(place.Container, "no-pressure")));
        await using var service = new RunningService(running.Driver, Timing(remoteInterval: TimeSpan.FromMilliseconds(300)), walkPacer: pacer);

        await Until(() => File.Exists(Path.Combine(running.RootPath, "unreported.txt")));
        Assert.Equal(delivered, running.Events.WholeReadsDelivered);
    }

    /// <summary>
    /// A local whole read that finds nothing changes no root's state, and is still written to the log with the state each
    /// root reached, so the log shows that every verification ran.
    /// </summary>
    [Fact]
    public async Task EveryLocalWholeReadIsWrittenToTheLogEvenWhenItFindsNothing()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var written = new StringWriter();
        var log = TextWriter.Synchronized(written);
        var timing = Timing(remoteInterval: Hour) with { LocalVerification = TimeSpan.FromMilliseconds(300) };
        await using var service = new RunningService(running.Driver, timing, log);

        // The synchronised writer locks on itself, so reading the text it wraps under the same lock never meets a write.
        string[] Lines()
        {
            lock (log)
            {
                return written.ToString().Split('\n');
            }
        }

        await Until(() => Lines().Any(line => line.StartsWith("local whole read", StringComparison.Ordinal)));
        var local = Lines().First(line => line.StartsWith("local whole read", StringComparison.Ordinal));
        Assert.Contains($"root {running.Root.Id} UpToDate", local, StringComparison.Ordinal);
        Assert.Contains("next due", local, StringComparison.Ordinal);
        Assert.DoesNotContain(Lines(), line => line.StartsWith("remote whole read", StringComparison.Ordinal));
    }

    /// <summary>
    /// A failing root backs off on its own schedule, and another root's local change is still passed at once rather
    /// than waiting out the failing root's backoff.
    /// </summary>
    [Fact]
    public async Task FailingRootBacksOffAloneWhileAnotherFollowsItsChanges()
    {
        using var place = new Place();
        Directory.CreateDirectory(place.State);
        var failingPath = Path.Combine(place.Container, "failing");
        var healthyPath = Path.Combine(place.Container, "healthy");
        Directory.CreateDirectory(failingPath);
        Directory.CreateDirectory(healthyPath);
        using var registry = new RootRegistry(Path.Combine(place.State, "registry.sqlite"));
        var failing = registry.Register(LocalRootBinding.Probe(failingPath), "remote-failing", DateTimeOffset.UtcNow);
        var healthy = registry.Register(LocalRootBinding.Probe(healthyPath), "remote-healthy", DateTimeOffset.UtcNow);
        var trees = new Dictionary<int, SyntheticTree<string>>();
        long next = 0;
        RemoteReplica Replica(RegisteredRoot root)
        {
            var tree = trees[root.Id] = new SyntheticTree<string>(() => $"link-{Interlocked.Increment(ref next)}", () => $"rev-{Interlocked.Increment(ref next)}", DateTime.UtcNow);
            var client = new SyntheticFileSystemClient<string>($"remote-{root.Id}", tree, new RootInfo<string>(root.Id, VolumeId: 1, tree.Root.Id) { IsEnabled = true }, false, true, true) { CommitsDuringTransfer = true };
            if (root.Id == failing.Id)
            {
                tree.File(tree.Root, "remote.txt", "remote"u8.ToArray());
                client.FailListingPartway = (_, _) => FileSystemErrorCode.ServerError;
            }

            return new RemoteReplica(client, new SyntheticEventLog<string>(volumeId: 1), tree.Root.Id, new SyntheticRemoteInspector(tree, client));
        }

        await using var driver = new SyncDriver(place.State, registry, Replica, NullLoggerFactory.Instance, TimeProvider.System);
        await driver.StartAsync(Cancel);
        await using var service = new RunningService(driver, Timing(remoteInterval: Hour) with { FirstBackoff = Hour, LongestBackoff = Hour });
        await Until(() => driver.LatestStatuses() is { Count: 2 } statuses
            && statuses.Single(status => status.RootId == failing.Id).State == RootState.Failed
            && statuses.Single(status => status.RootId == healthy.Id).State == RootState.UpToDate);

        await File.WriteAllTextAsync(Path.Combine(healthyPath, "new.txt"), "new", Cancel);

        await Until(() => trees[healthy.Id].FindPath(trees[healthy.Id].Root, "new.txt") is not null);
    }

    /// <summary>
    /// Given a pacer, the service walks its root's remote folder beside its passes, and its stop ends the walk part-way:
    /// the stop returns within its bound and no listing begins after it.
    /// </summary>
    [Fact]
    public async Task TheServiceWalksItsRootsBesideItsPassesUntilItsStop()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        for (var folder = 0; folder < 10; folder++)
        {
            Directory.CreateDirectory(Path.Combine(running.RootPath, $"f{folder}"));
        }

        for (var pass = 0; pass < 6 && running.Tree.FindPath(running.Tree.Root, "f9") is null; pass++)
        {
            await running.PassAsync();
        }

        Assert.NotNull(running.Tree.FindPath(running.Tree.Root, "f9"));
        var listed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        running.Remote.ListingHold = path =>
        {
            listed.Enqueue(path);
            return null;
        };

        // Readings that cannot be read cost each listing the pacer's fallback pause, so the walk is still going at the stop.
        var pacer = new PressurePacer(new PressurePacerOptions(10, 10, 1, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(20), Path.Combine(place.Container, "no-pressure")));
        var service = new RunningService(running.Driver, Timing(remoteInterval: Hour), walkPacer: pacer);
        await Until(() => listed.Count >= 2);

        var stopped = service.StopAsync();
        Assert.Same(stopped, await Task.WhenAny(stopped, Task.Delay(TimeSpan.FromSeconds(10), Cancel)));
        var atStop = listed.Count;
        await Task.Delay(TimeSpan.FromMilliseconds(500), Cancel);
        Assert.Equal(atStop, listed.Count);
        Assert.True(atStop < 11);
        await service.DisposeAsync();
    }

    private static ServiceTiming Timing(TimeSpan remoteInterval) =>
        new(Tick: TimeSpan.FromMilliseconds(20), remoteInterval, FirstBackoff: TimeSpan.FromMilliseconds(200), LongestBackoff: TimeSpan.FromSeconds(1), StopGrace: TimeSpan.FromSeconds(5), LocalVerification: Hour);

    private static RunningService Run(RunningDriver running, ServiceTiming timing) => new(running.Driver, timing);

    private static Task<ControlResponse> SendAsync(Place place, string operation, JsonObject? arguments, string? key) =>
        CommandClient.SendAsync(place.Socket("control"), new ControlRequest(Protocol.Version, Guid.NewGuid().ToString("N"), operation, key, arguments, "test"), TimeSpan.FromSeconds(30), Cancel);

    /// <summary>
    /// Waits for a condition the service brings about, failing only if it never holds. The wait ends the moment it holds,
    /// so its ceiling costs nothing when the service works; it is set a minute out, well beyond the client's own pacing of
    /// a four-second upload deferral and a pass a second, so a machine loaded by other suites never fails correct work.
    /// </summary>
    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(1);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Cancel);
        }

        Assert.True(condition());
    }

    private static uint Owner() =>
        uint.Parse(File.ReadLines("/proc/self/status").First(line => line.StartsWith("Uid:", StringComparison.Ordinal)).Split('\t', StringSplitOptions.RemoveEmptyEntries)[2], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A service loop running in the background until it is stopped or disposed.</summary>
    private sealed class RunningService : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public RunningService(SyncDriver driver, ServiceTiming timing, TextWriter? log = null, PressurePacer? walkPacer = null)
        {
            _loop = Task.Run(() => new ServiceHost(driver, timing, log ?? TextWriter.Null, TimeProvider.System, walkPacer: walkPacer).RunAsync(_stop.Token), Cancel);
        }

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await _loop;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_loop.IsCompleted)
            {
                await StopAsync();
            }

            _stop.Dispose();
        }
    }
}
