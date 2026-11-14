using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The sign-out: an admitted operation in the service's scope that ends the session once through the delegate the service
/// gives, fails truthfully when Proton does not confirm the end, signs every root out through the state an ended session
/// already reports, and never guesses whether an interrupted attempt ended the session.
/// </summary>
public sealed class SignOutTests
{
    /// <summary>The reason a sign-out ends its session with, as the service's remote drive words it.</summary>
    private const string Reason = "Signed out on this computer. Sign in again to sync";

    /// <summary>A completed sign-out ends the session once, and every root's next pass reports it signed out with the reason.</summary>
    [Fact]
    public async Task ASignOutEndsTheSessionOnceAndSignsEveryRootOut()
    {
        await using var world = new DriverWorld();
        world.Register("a");
        world.Register("b");
        world.Write("a", "a.txt", Content("a", 1));
        world.Write("b", "b.txt", Content("b", 1));
        await world.StartDriverAsync();
        Assert.All(await world.PassAsync(), status => Assert.Equal(RootState.UpToDate, status.State));
        var calls = 0;

        var operation = await world.Driver!.AdmitSignOutAsync(
            _ =>
            {
                calls++;
                world.Session.Ended = Reason;
                return Task.CompletedTask;
            },
            Key(),
            "{}",
            "test",
            Cancel);

        Assert.Equal(OperationState.Completed, operation.State);
        Assert.Equal(SyncDriver.SignedOutResult, operation.Result);
        Assert.Equal(1, calls);
        var statuses = await world.PassAsync();
        Assert.Equal(2, statuses.Count);
        Assert.All(statuses, status => Assert.Equal((RootState.SignedOut, Reason), (status.State, status.Reason)));
    }

    /// <summary>A key repeated with the same request is answered with the operation as it stands, and the session is not ended again.</summary>
    [Fact]
    public async Task ARepeatedKeyIsAnsweredWithTheOperationWithoutEndingTheSessionAgain()
    {
        await using var world = new DriverWorld();
        await SyncedAsync(world);
        var calls = 0;
        Task End(CancellationToken cancellationToken)
        {
            calls++;
            world.Session.Ended = Reason;
            return Task.CompletedTask;
        }

        var key = Key();
        var first = await world.Driver!.AdmitSignOutAsync(End, key, "{}", "test", Cancel);
        var again = await world.Driver.AdmitSignOutAsync(End, key, "{}", "test", Cancel);

        Assert.Equal((OperationState.Completed, first.OperationId), (again.State, again.OperationId));
        Assert.Equal(SyncDriver.SignedOutResult, again.Result);
        Assert.Equal(1, calls);
    }

    /// <summary>A session whose end Proton does not confirm fails the operation with the outcome's text and never the failure's own words, and the roots keep synchronising.</summary>
    [Fact]
    public async Task AnUnconfirmedEndFailsTheOperationAndKeepsTheRootsSynchronising()
    {
        await using var world = new DriverWorld();
        await SyncedAsync(world);

        var operation = await world.Driver!.AdmitSignOutAsync(_ => throw new HttpRequestException("the failure's own words"), Key(), "{}", "test", Cancel);

        Assert.Equal(OperationState.Failed, operation.State);
        Assert.StartsWith("failed:", operation.Result, StringComparison.Ordinal);
        Assert.DoesNotContain("the failure's own words", operation.Result, StringComparison.Ordinal);
        Assert.Null(world.Session.Ended);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
    }

    /// <summary>A stop between the admission and the session's end fails the operation at the next start, since only the session knows whether Proton ended it.</summary>
    [Fact]
    public async Task AStopBetweenTheAdmissionAndTheEndFailsTheOperationAtTheNextStart()
    {
        await using var world = new DriverWorld();
        await SyncedAsync(world);
        world.CrashWhen = point => point == "step:sign_out:admitted:after:";

        await Assert.ThrowsAsync<CrashedException>(() => world.Driver!.AdmitSignOutAsync(
            _ =>
            {
                world.Session.Ended = Reason;
                return Task.CompletedTask;
            },
            Key(),
            "{}",
            "test",
            Cancel));
        await world.RestartAfterCrashAsync();

        var operation = Assert.Single(world.Driver!.Journal.Operations.OfRoot(SyncDriver.ServiceScope), operation => operation.Kind == "sign_out");
        Assert.Equal(OperationState.Failed, operation.State);
        Assert.StartsWith("interrupted", operation.Result, StringComparison.Ordinal);
        Assert.Null(world.Session.Ended);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
    }

    private static string Key() => $"sign-out-{Guid.NewGuid():N}";

    /// <summary>Registers one root with a file and settles it, so a sign-out starts from a synchronised root.</summary>
    private static async Task<RegisteredRoot> SyncedAsync(DriverWorld world)
    {
        var root = world.Register("r");
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);
        return root;
    }
}
