using System.Text.Json;
using DriveLinux.Service.Control;
using DriveLinux.Service.Remote;
using DriveLinux.Sync;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The account read: Proton's user answer read into address and storage, and the socket's answer and refusals.</summary>
public sealed class AccountTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A successful user answer gives the address, display name and storage.</summary>
    [Fact]
    public void AUserAnswerGivesTheAddressAndStorage()
    {
        using var answer = JsonDocument.Parse("""{"Code":1000,"User":{"ID":"u","Name":"n","DisplayName":"Test Person","Email":"test@example.invalid","MaxSpace":1000,"UsedSpace":250}}""");

        var summary = AccountSummary.FromUserResponse(answer.RootElement);

        Assert.Equal(new AccountSummary("test@example.invalid", "Test Person", 250, 1000), summary);
    }

    /// <summary>An answer that is not a success, or lacks the address or storage, is refused rather than read as empty.</summary>
    [Theory]
    [InlineData("""{"Code":2000,"User":{"Email":"a@example.invalid","MaxSpace":1,"UsedSpace":0}}""")]
    [InlineData("""{"Code":1000,"User":{"MaxSpace":1,"UsedSpace":0}}""")]
    [InlineData("""{"Code":1000,"User":{"Email":"a@example.invalid","MaxSpace":1}}""")]
    [InlineData("""{"Code":1000}""")]
    public void AnIncompleteAnswerIsRefused(string json)
    {
        using var answer = JsonDocument.Parse(json);

        Assert.Throws<InvalidDataException>(() => AccountSummary.FromUserResponse(answer.RootElement));
    }

    /// <summary>The socket answers the account a reader gives, and refuses when the read fails or no reader exists.</summary>
    [Fact]
    public async Task TheSocketAnswersTheAccountOrRefuses()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);

        var answered = await new DriverControl(running.Driver, account: new Reader(new AccountSummary("a@example.invalid", null, 5, 10))).HandleAsync(Request(), Cancel);
        var failed = await new DriverControl(running.Driver, account: new Reader(null)).HandleAsync(Request(), Cancel);
        var none = await new DriverControl(running.Driver).HandleAsync(Request(), Cancel);

        Assert.Equal(ResultClass.Completed, answered.Class);
        Assert.Equal(("a@example.invalid", 5L, 10L), (answered.Result!["address"]!.GetValue<string>(), answered.Result["used_bytes"]!.GetValue<long>(), answered.Result["max_bytes"]!.GetValue<long>()));
        Assert.Equal((ResultClass.Refused, "account_unavailable"), (failed.Class, failed.Error!.Code));
        Assert.Equal((ResultClass.Refused, "unsupported"), (none.Class, none.Error!.Code));
    }

    /// <summary>
    /// The session read answers whether the session stands and why it ended, and an ended session's account read is
    /// refused as signed out without the reader being asked; a service without a session refuses the read as unsupported.
    /// </summary>
    [Fact]
    public async Task AnEndedSessionIsAnsweredAsSignedOut()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var session = new Session();
        var reader = new Reader(new AccountSummary("a@example.invalid", null, 5, 10));
        var control = new DriverControl(running.Driver, account: reader, sessionState: session);

        var standing = await control.HandleAsync(Request("session"), Cancel);
        session.Ended = "Signed out on this computer. Sign in again to sync";
        var ended = await control.HandleAsync(Request("session"), Cancel);
        var account = await control.HandleAsync(Request(), Cancel);
        var none = await new DriverControl(running.Driver).HandleAsync(Request("session"), Cancel);

        Assert.Equal((true, null), (standing.Result!["signed_in"]!.GetValue<bool>(), standing.Result["reason"]?.GetValue<string>()));
        Assert.Equal((false, session.Ended), (ended.Result!["signed_in"]!.GetValue<bool>(), ended.Result["reason"]?.GetValue<string>()));
        Assert.Equal((ResultClass.Refused, "signed_out", session.Ended), (account.Class, account.Error!.Code, account.Error.Message));
        Assert.Equal(0, reader.Reads);
        Assert.Equal((ResultClass.Refused, "unsupported"), (none.Class, none.Error!.Code));
    }

    private static ControlRequest Request(string operation = "account") => new(Protocol.Version, Guid.NewGuid().ToString("N"), operation, null, null, "test");

    private sealed class Session : ISessionState
    {
        public string? Ended { get; set; }
    }

    /// <summary>Answers a fixed summary, or fails as a request to Proton would when none is given.</summary>
    private sealed class Reader(AccountSummary? summary) : IAccountReader
    {
        public int Reads { get; private set; }

        public Task<AccountSummary> AccountAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return summary is { } known ? Task.FromResult(known) : Task.FromException<AccountSummary>(new HttpRequestException("unreachable"));
        }
    }
}
