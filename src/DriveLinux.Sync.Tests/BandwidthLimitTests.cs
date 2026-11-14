using System.Text.Json.Nodes;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The bandwidth limits: turns handed out at the limit's rate with nothing saved up while idle, limits outside the
/// accepted range refused, and a change that survives a restart or settles truthfully after a crash.
/// </summary>
public sealed class BandwidthLimitTests
{
    private const long MiB = 1024 * 1024;

    /// <summary>At a mebibyte a second each 64 KiB piece after the first waits a sixteenth of a second more.</summary>
    [Fact]
    public void TurnsAreHandedOutAtTheLimitsRate()
    {
        var clock = new ManualClock();
        var limit = new RateLimit(clock) { BytesPerSecond = MiB };

        Assert.Equal(TimeSpan.Zero, limit.Reserve(RateLimit.Piece));
        Assert.Equal(TimeSpan.FromSeconds(1.0 / 16), limit.Reserve(RateLimit.Piece));
        Assert.Equal(TimeSpan.FromSeconds(2.0 / 16), limit.Reserve(RateLimit.Piece));
    }

    /// <summary>Time left unused while nothing moves is not saved up into a burst.</summary>
    [Fact]
    public void IdleTimeIsNotSavedUp()
    {
        var clock = new ManualClock();
        var limit = new RateLimit(clock) { BytesPerSecond = MiB };
        limit.Reserve(RateLimit.Piece);

        clock.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(TimeSpan.Zero, limit.Reserve(RateLimit.Piece));
        Assert.Equal(TimeSpan.FromSeconds(1.0 / 16), limit.Reserve(RateLimit.Piece));
    }

    /// <summary>With no limit nothing waits, and setting one afresh starts from now, not from turns already given.</summary>
    [Fact]
    public void NoLimitWaitsForNothingAndANewLimitStartsFromNow()
    {
        var clock = new ManualClock();
        var limit = new RateLimit(clock);
        Assert.Equal(TimeSpan.Zero, limit.Reserve(RateLimit.Piece));

        limit.BytesPerSecond = MiB;
        limit.Reserve(RateLimit.Piece);
        limit.Reserve(RateLimit.Piece);
        limit.BytesPerSecond = 2 * MiB;

        Assert.Equal(TimeSpan.Zero, limit.Reserve(RateLimit.Piece));
        Assert.Equal(TimeSpan.FromSeconds(1.0 / 32), limit.Reserve(RateLimit.Piece));
    }

    /// <summary>Zero and the range from the floor to the ceiling are held; anything else is refused.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(BandwidthLimits.Floor, true)]
    [InlineData(BandwidthLimits.Ceiling, true)]
    [InlineData(BandwidthLimits.Floor - 1, false)]
    [InlineData(BandwidthLimits.Ceiling + 1, false)]
    [InlineData(-1, false)]
    public void LimitsOutsideTheRangeAreRefused(long bytesPerSecond, bool held) =>
        Assert.Equal(held, BandwidthLimits.Refusal(bytesPerSecond) is null);

    /// <summary>A refused limit records nothing and changes no limit in force.</summary>
    [Fact]
    public async Task ARefusedLimitRecordsNothing()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();

        var refusal = await Assert.ThrowsAsync<AdmissionRefusedException>(() => SetAsync(world, 1024, 0));

        Assert.Equal("invalid_limit", refusal.Code);
        Assert.Equal((0L, 0L), world.Registry.BandwidthLimits());
        Assert.DoesNotContain(world.Driver!.Journal.Operations.OfRoot(SyncDriver.ServiceScope), operation => operation.Kind == "set_bandwidth");
    }

    /// <summary>Limits set through the driver are in force at once and again after a restart.</summary>
    [Fact]
    public async Task LimitsHoldAcrossARestart()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();

        var operation = await SetAsync(world, 2 * MiB, 8 * MiB);
        Assert.Equal(OperationState.Completed, operation.State);
        Assert.Equal(2 * MiB, world.Driver!.Bandwidth.Upload.BytesPerSecond);

        await world.RestartDriverAsync();

        Assert.Equal(2 * MiB, world.Driver!.Bandwidth.Upload.BytesPerSecond);
        Assert.Equal(8 * MiB, world.Driver.Bandwidth.Download.BytesPerSecond);
    }

    /// <summary>A stop after the commit leaves the limits in force and the operation completed at the next start.</summary>
    [Fact]
    public async Task LimitsCommittedBeforeACrashAreInForceAfterIt()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.CrashWhen = point => point == "step:set_bandwidth:committed:after:";

        await Assert.ThrowsAsync<CrashedException>(() => SetAsync(world, 2 * MiB, 0));
        await world.RestartAfterCrashAsync();

        var operation = Assert.Single(world.Driver!.Journal.Operations.OfRoot(SyncDriver.ServiceScope), operation => operation.Kind == "set_bandwidth");
        Assert.Equal(OperationState.Completed, operation.State);
        Assert.Equal(2 * MiB, world.Driver.Bandwidth.Upload.BytesPerSecond);
        Assert.Equal(0, world.Driver.Bandwidth.Download.BytesPerSecond);
    }

    /// <summary>A stop before the commit fails the operation, and the limits stay as they were.</summary>
    [Fact]
    public async Task LimitsAdmittedButNotCommittedBeforeACrashAreNotInForce()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        await SetAsync(world, 4 * MiB, 4 * MiB);
        world.CrashWhen = point => point == "step:set_bandwidth:admitted:after:";

        await Assert.ThrowsAsync<CrashedException>(() => SetAsync(world, 2 * MiB, 0, key: "lost"));
        await world.RestartAfterCrashAsync();

        var lost = world.Driver!.Journal.Operations.OfRoot(SyncDriver.ServiceScope).Single(operation => operation.IdempotencyKey.StartsWith("lost", StringComparison.Ordinal));
        Assert.Equal(OperationState.Failed, lost.State);
        Assert.StartsWith("interrupted", lost.Result, StringComparison.Ordinal);
        Assert.Equal(4 * MiB, world.Driver.Bandwidth.Upload.BytesPerSecond);
        Assert.Equal(4 * MiB, world.Driver.Bandwidth.Download.BytesPerSecond);
    }

    /// <summary>Admits a change with the arguments the control socket records.</summary>
    private static Task<OperationRecord> SetAsync(DriverWorld world, long upload, long download, string key = "bandwidth")
    {
        var payload = new JsonObject { ["upload_bytes_per_second"] = upload, ["download_bytes_per_second"] = download }.ToJsonString();
        return world.Driver!.AdmitSetBandwidthAsync(upload, download, $"{key}-{Guid.NewGuid():N}", payload, "test", Cancel);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerDay;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
