using System.Diagnostics;
using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>
/// Background work waits on the machine's own pressure readings: it goes at once on a quiet machine, waits while any
/// reading stands above its threshold, never waits past its floor, keeps a slow fixed pace where the readings cannot be
/// read, and measures every wait on a clock that a step of the wall clock does not move.
/// </summary>
public sealed class PressurePacerTests : IDisposable
{
    private static readonly PressurePacerOptions Options = new(
        CpuThreshold: 20, IoThreshold: 20, MemoryThreshold: 5,
        Floor: TimeSpan.FromMilliseconds(600), FallbackPause: TimeSpan.FromMilliseconds(300), Poll: TimeSpan.FromMilliseconds(25));

    /// <summary>How early a system timer may fire by a stopwatch's measure; the fixed pause rests on a timer alone.</summary>
    private static readonly TimeSpan TimerSlack = TimeSpan.FromMilliseconds(25);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private readonly string _pressure = Path.Combine(Path.GetTempPath(), $"pdl-psi-{Guid.NewGuid():N}");

    public PressurePacerTests()
    {
        Directory.CreateDirectory(_pressure);
        Write(cpu: 0, io: 0, memory: 0);
    }

    public void Dispose() => Directory.Delete(_pressure, recursive: true);

    [Fact]
    public async Task AQuietMachineLetsWorkGoAtOnce()
    {
        var (outcome, took) = await TimedAsync(new PressurePacer(Options with { PressureDirectory = _pressure }));
        Assert.Equal(PaceOutcome.Clear, outcome);
        Assert.True(took < TimeSpan.FromMilliseconds(200), $"took {took}");
    }

    [Theory]
    [InlineData(50, 0, 0)]
    [InlineData(0, 50, 0)]
    [InlineData(0, 0, 10)]
    public async Task PressureAboveAnyThresholdHoldsWorkUntilItFalls(double cpu, double io, double memory)
    {
        Write(cpu, io, memory);
        var pacer = new PressurePacer(Options with { PressureDirectory = _pressure, Floor = TimeSpan.FromSeconds(10) });
        var waiting = TimedAsync(pacer);
        await Task.Delay(TimeSpan.FromMilliseconds(300), Cancel);
        Assert.False(waiting.IsCompleted);
        Write(cpu: 0, io: 0, memory: 0);
        var (outcome, took) = await waiting;
        Assert.Equal(PaceOutcome.Clear, outcome);
        Assert.InRange(took, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task PressureWithoutEndSlowsWorkToItsFloorWithoutStoppingIt()
    {
        Write(cpu: 90, io: 90, memory: 90);
        var pacer = new PressurePacer(Options with { PressureDirectory = _pressure });
        for (var unit = 0; unit < 3; unit++)
        {
            var (outcome, took) = await TimedAsync(pacer);
            Assert.Equal(PaceOutcome.Floor, outcome);
            Assert.InRange(took, Options.Floor, Options.Floor + TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task ReadingsThatCannotBeReadKeepASlowFixedPace()
    {
        Directory.Delete(_pressure, recursive: true);
        var pacer = new PressurePacer(Options with { PressureDirectory = _pressure });
        var (outcome, took) = await TimedAsync(pacer);
        Assert.Equal(PaceOutcome.Fallback, outcome);
        Assert.InRange(took, Options.FallbackPause - TimerSlack, Options.FallbackPause + TimeSpan.FromSeconds(1));
        Directory.CreateDirectory(_pressure);
    }

    [Theory]
    [InlineData("some avg10=")]
    [InlineData("some avg60=1.00 total=4")]
    [InlineData("full avg10=0.00 avg60=0.00 avg300=0.00 total=1")]
    [InlineData("some avg10=-3.00 avg60=0.00 avg300=0.00 total=1")]
    [InlineData("some avg10=NaN avg60=0.00 avg300=0.00 total=1")]
    public async Task AReadingInAnUnexpectedShapeCountsAsUnreadable(string content)
    {
        File.WriteAllText(Path.Combine(_pressure, "io"), content + "\n");
        var (outcome, took) = await TimedAsync(new PressurePacer(Options with { PressureDirectory = _pressure }));
        Assert.Equal(PaceOutcome.Fallback, outcome);
        Assert.True(took >= Options.FallbackPause - TimerSlack, $"took {took}");
    }

    [Fact]
    public async Task AStopEndsAWaitAtOnce()
    {
        Write(cpu: 90, io: 0, memory: 0);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var pacer = new PressurePacer(Options with { PressureDirectory = _pressure, Floor = TimeSpan.FromSeconds(30) });
        var waiting = pacer.WaitAsync(stop.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(150), Cancel);
        var stopped = Stopwatch.StartNew();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(stopped.Elapsed < TimeSpan.FromMilliseconds(500), $"took {stopped.Elapsed}");
    }

    [Fact]
    public async Task AStepOfTheWallClockMovesNoWait()
    {
        Write(cpu: 90, io: 0, memory: 0);
        var pacer = new PressurePacer(Options with { PressureDirectory = _pressure }, new SteppingClock());
        var (outcome, took) = await TimedAsync(pacer);
        Assert.Equal(PaceOutcome.Floor, outcome);
        Assert.InRange(took, Options.Floor, Options.Floor + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task AListingGateWaitsOnTheMachineOnlyEveryNthListing()
    {
        Write(cpu: 90, io: 0, memory: 0);
        var gate = new ListingGate(new PressurePacer(Options with { PressureDirectory = _pressure, Floor = TimeSpan.FromMilliseconds(200) }), every: 5);
        var watch = Stopwatch.StartNew();
        for (var listing = 0; listing < 10; listing++)
        {
            await gate.WaitAsync(Cancel);
        }

        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1500));
    }

    [Fact]
    public async Task ADirectoryListingWaitsAtItsGateWhileTheMachineIsUnderPressure()
    {
        using var tree = new TestTree();
        Directory.CreateDirectory(tree.Full("docs"));
        File.WriteAllText(tree.Full("docs/a.txt"), "a");
        var docs = await tree.DirectoryInfoAsync("docs");
        tree.Client.ListingGate = new ListingGate(new PressurePacer(Options with { PressureDirectory = _pressure, Floor = TimeSpan.FromMilliseconds(400) }), every: 1);

        var quiet = Stopwatch.StartNew();
        Assert.Single(await tree.ListAsync(docs));
        Assert.True(quiet.Elapsed < TimeSpan.FromMilliseconds(300), $"took {quiet.Elapsed}");

        Write(cpu: 0, io: 90, memory: 0);
        var held = Stopwatch.StartNew();
        Assert.Single(await tree.ListAsync(docs));
        Assert.True(held.Elapsed >= TimeSpan.FromMilliseconds(400), $"took {held.Elapsed}");
    }

    /// <summary>One wait, bounded so a pacer that never lets work go fails its test instead of holding it.</summary>
    private static async Task<(PaceOutcome Outcome, TimeSpan Took)> TimedAsync(PressurePacer pacer)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        bound.CancelAfter(TimeSpan.FromSeconds(15));
        var watch = Stopwatch.StartNew();
        var outcome = await pacer.WaitAsync(bound.Token);
        return (outcome, watch.Elapsed);
    }

    private void Write(double cpu, double io, double memory)
    {
        foreach (var (name, value) in new[] { ("cpu", cpu), ("io", io), ("memory", memory) })
        {
            var path = Path.Combine(_pressure, name);
            File.WriteAllText(path + ".tmp", $"some avg10={value:F2} avg60=0.00 avg300=0.00 total=1\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=1\n");
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }

    /// <summary>A wall clock a day ahead and moving back an hour at every reading, with the system's timers and timestamps.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private int _readings;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddDays(1).AddHours(-Interlocked.Increment(ref _readings));
    }
}
