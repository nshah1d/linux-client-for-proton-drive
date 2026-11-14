using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// A pause may name the time it ends: the root stays paused, saying until when, through restarts, and resumes at its
/// first pass after that time; a time already past, or one that does not state its offset, is refused and pauses nothing.
/// </summary>
public sealed class TimedPauseTests
{
    /// <summary>A root paused until a time stays paused before it, says so in status, and resumes at the first pass after it.</summary>
    [Fact]
    public async Task APauseEndsAtTheTimeItNames()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("r", "a.txt", "a"u8.ToArray());
        var root = await world.RegisterThroughDriverAsync("r", _ => { });
        await world.PassAsync();
        var until = DateTimeOffset.UtcNow.AddSeconds(2);

        var pause = Pause(world, root, until);
        var paused = Assert.Single(await world.PassAsync());

        Assert.Equal(OperationState.Completed, pause.State);
        Assert.Equal(RootState.Paused, paused.State);
        Assert.Contains("Paused until", paused.Reason, StringComparison.Ordinal);
        await Task.Delay(until - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(300), Cancel);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        Assert.False(Assert.Single(world.Registry.Roots()).Paused);
        Assert.Null(world.Registry.PausedUntil(root.Id));
    }

    /// <summary>A pause until a time survives a restart and is still in force after it.</summary>
    [Fact]
    public async Task APauseUntilATimeHoldsAcrossARestart()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("r", "a.txt", "a"u8.ToArray());
        var root = await world.RegisterThroughDriverAsync("r", _ => { });
        await world.PassAsync();
        Pause(world, root, DateTimeOffset.UtcNow.AddHours(1));

        await world.RestartDriverAsync();
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.Paused, status.State);
        Assert.Contains("Paused until", status.Reason, StringComparison.Ordinal);
    }

    /// <summary>A pause naming a time already past is refused, and the root keeps running.</summary>
    [Fact]
    public async Task APauseUntilATimePastIsRefused()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("r", "a.txt", "a"u8.ToArray());
        var root = await world.RegisterThroughDriverAsync("r", _ => { });
        await world.PassAsync();

        var pause = Pause(world, root, DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.Equal(OperationState.Failed, pause.State);
        Assert.StartsWith("invalid_until", pause.Result, StringComparison.Ordinal);
        Assert.False(Assert.Single(world.Registry.Roots()).Paused);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
    }

    /// <summary>
    /// A pause naming an hour ahead without its offset is refused, because the service would read it in its own zone, and
    /// the root keeps running; the same hour with its offset, or in UTC, pauses it.
    /// </summary>
    [Fact]
    public async Task APauseUntilATimeWithoutItsOffsetIsRefused()
    {
        await using var world = new DriverWorld();
        await world.StartDriverAsync();
        world.Write("r", "a.txt", "a"u8.ToArray());
        var root = await world.RegisterThroughDriverAsync("r", _ => { });
        await world.PassAsync();
        var hourAhead = DateTimeOffset.Now.AddHours(1);

        var unstated = Pause(world, root, hourAhead.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));

        Assert.Equal(OperationState.Failed, unstated.State);
        Assert.StartsWith("invalid_until", unstated.Result, StringComparison.Ordinal);
        Assert.False(Assert.Single(world.Registry.Roots()).Paused);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.Equal(OperationState.Completed, Pause(world, root, hourAhead.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).State);
        Assert.Equal(OperationState.Completed, Pause(world, root, hourAhead.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)).State);
        Assert.True(Assert.Single(world.Registry.Roots()).Paused);
    }

    private static OperationRecord Pause(DriverWorld world, RegisteredRoot root, DateTimeOffset until) =>
        Pause(world, root, until.ToString("O", CultureInfo.InvariantCulture));

    private static OperationRecord Pause(DriverWorld world, RegisteredRoot root, string until) =>
        world.Driver!.Admit(
            "pause",
            root.Id,
            $"pause-{Guid.NewGuid():N}",
            new JsonObject { ["until"] = until }.ToJsonString(),
            "test",
            expectedGeneration: null);
}
