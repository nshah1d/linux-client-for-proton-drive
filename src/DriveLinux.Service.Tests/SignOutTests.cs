using DriveLinux.Service.Control;
using DriveLinux.Service.Remote;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The sign-out through the socket: the session the service holds is ended on Proton once, or the request is refused.</summary>
public sealed class SignOutTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// The socket answers a sign-out with the completed operation and ends the session once, answers a failed end as
    /// failed, and refuses the operation when no key is given or the service holds no session.
    /// </summary>
    [Fact]
    public async Task TheSocketEndsTheSessionOnceOrRefuses()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var ender = new Ender();
        var failing = new Ender(fails: true);

        var answered = await new DriverControl(running.Driver, session: ender).HandleAsync(Request("sign-out-1"), Cancel);
        var again = await new DriverControl(running.Driver, session: ender).HandleAsync(Request("sign-out-1"), Cancel);
        var failed = await new DriverControl(running.Driver, session: failing).HandleAsync(Request("sign-out-2"), Cancel);
        var keyless = await new DriverControl(running.Driver, session: ender).HandleAsync(Request(), Cancel);
        var none = await new DriverControl(running.Driver).HandleAsync(Request("sign-out-3"), Cancel);

        Assert.Equal(ResultClass.Accepted, answered.Class);
        Assert.Equal("completed", answered.Result!["state"]!.GetValue<string>());
        Assert.Equal(answered.Result["operation_id"]!.GetValue<string>(), again.Result!["operation_id"]!.GetValue<string>());
        Assert.Equal(1, ender.Calls);
        Assert.Equal(ResultClass.Failed, failed.Class);
        Assert.Equal("failed", failed.Result!["state"]!.GetValue<string>());
        Assert.DoesNotContain("Proton is unreachable today", failed.Result["result"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal((ResultClass.Refused, "idempotency_key_required"), (keyless.Class, keyless.Error!.Code));
        Assert.Equal((ResultClass.Refused, "unsupported"), (none.Class, none.Error!.Code));
    }

    private static ControlRequest Request(string? key = null) => new(Protocol.Version, Guid.NewGuid().ToString("N"), "sign_out", key, null, "test");

    /// <summary>Ends the session as Proton confirms it, or fails as a request to Proton would when told to.</summary>
    private sealed class Ender(bool fails = false) : ISessionEnder
    {
        public int Calls { get; private set; }

        public Task EndSessionAsync()
        {
            Calls++;
            return fails ? Task.FromException(new HttpRequestException("Proton is unreachable today")) : Task.CompletedTask;
        }
    }
}
