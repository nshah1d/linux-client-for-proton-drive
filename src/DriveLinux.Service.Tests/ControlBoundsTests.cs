using System.Text.Json.Nodes;
using DriveLinux.Service.Control;
using DriveLinux.Service.Remote;
using DriveLinux.Sync;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>What a caller of the socket can leave behind in the service, and how an argument of the wrong kind is answered.</summary>
public sealed class ControlBoundsTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static ControlRequest Request(string operation, JsonObject? arguments, string? key = null) =>
        new(Protocol.Version, Guid.NewGuid().ToString("N"), operation, key, arguments, "test");

    /// <summary>However many keys a caller invents, the service holds a bounded number of their outcomes.</summary>
    [Fact]
    public async Task AFloodOfKeyedRequestsHoldsABoundedNumberOfOutcomes()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver) { MostOutcomesKept = 8 };

        for (var index = 0; index < 40; index++)
        {
            await control.HandleAsync(Request("pause", new JsonObject { ["root_id"] = 1 }, $"key-{index}"), Cancel);
        }

        Assert.InRange(control.OutcomesHeld, 1, 8);
    }

    /// <summary>A held request costs the same whatever arguments it arrived with.</summary>
    [Fact]
    public async Task AHeldRequestDoesNotKeepItsArguments()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver);

        await control.HandleAsync(Request("pause", new JsonObject { ["root_id"] = 1, ["padding"] = new string('x', 100_000) }, "wide"), Cancel);

        Assert.InRange(control.LongestHeldKey, 1, 64);
    }

    /// <summary>Outcomes can repeat what their requests sent, so the bytes they hold are bounded as well as their number.</summary>
    [Fact]
    public async Task AFloodOfOutcomesHoldsABoundedNumberOfBytes()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver) { MostOutcomeBytesKept = 1024 };

        for (var index = 0; index < 40; index++)
        {
            await control.HandleAsync(Request("pause", new JsonObject { ["root_id"] = 1 }, $"key-{index}"), Cancel);
        }

        Assert.InRange(control.OutcomeBytesHeld, 1, 1024);
        Assert.InRange(control.OutcomesHeld, 1, 39);
    }

    /// <summary>A request's identity is given back with each answer and is no part of what is kept, whatever its length.</summary>
    [Fact]
    public async Task AHeldOutcomeKeepsNoRequestIdentity()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver);
        var request = new ControlRequest(Protocol.Version, new string('i', 100_000), "pause", "long-identity", new JsonObject { ["root_id"] = 1 }, "test");

        var answer = await control.HandleAsync(request, Cancel);

        Assert.Equal(request.RequestId, answer.RequestId);
        Assert.InRange(control.OutcomeBytesHeld, 1, 8192);
    }

    /// <summary>A key is kept for as long as its operation is, so one past the longest is refused as an invalid request.</summary>
    [Fact]
    public async Task AKeyPastTheLongestIsRefusedAsInvalid()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver);

        var answer = await control.HandleAsync(Request("pause", new JsonObject { ["root_id"] = 1 }, new string('k', 257)), Cancel);

        Assert.Equal(ResultClass.Refused, answer.Class);
        Assert.Equal("invalid_arguments", answer.Error!.Code);
    }

    /// <summary>An outcome is forgotten once its time has passed, so asking again then runs the request again.</summary>
    [Fact]
    public async Task AnOutcomePastItsTimeIsForgotten()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver) { OutcomeKept = TimeSpan.Zero };

        await control.HandleAsync(Request("pause", new JsonObject { ["root_id"] = 1 }, "gone"), Cancel);

        Assert.Equal(0, control.OutcomesHeld);
    }

    /// <summary>A plan with no key cannot be asked about again, so a Proton that does not answer ends it rather than holding the connection.</summary>
    [Fact]
    public async Task APlanWithNoKeyIsGivenUpWhenProtonDoesNotAnswer()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver, async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("never reached");
        })
        {
            KeylessPlanWithin = TimeSpan.FromMilliseconds(100),
        };
        var path = Path.Combine(place.Container, "plan");
        Directory.CreateDirectory(path);

        var asked = control.HandleAsync(Request("plan_add_root", new JsonObject { ["path"] = path, ["remote_path"] = "Plan" }), Cancel);
        Assert.Same(asked, await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(10), Cancel)));
        var answer = await asked;

        Assert.Equal(ResultClass.Refused, answer.Class);
        Assert.Equal("plan_timed_out", answer.Error!.Code);
    }

    /// <summary>What stops or undoes work is still heard when the work has taken every place.</summary>
    [Fact]
    public async Task APauseIsHeardWhenEveryPlaceForWorkIsTaken()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new DriverControl(running.Driver, async (_, _) =>
        {
            await release.Task;
            throw new InvalidOperationException("the test ends the wait");
        })
        {
            AnswerWithin = TimeSpan.FromMilliseconds(100),
            MostWorking = 1,
        };
        var path = Path.Combine(place.Container, "keyed");
        Directory.CreateDirectory(path);

        await control.HandleAsync(Request("plan_add_root", new JsonObject { ["path"] = path, ["remote_path"] = "Keyed" }, "plan"), Cancel);
        var pause = await control.HandleAsync(Request("pause", new JsonObject { ["root_id"] = running.Root.Id }, "pause"), Cancel);
        var other = await control.HandleAsync(Request("plan_add_root", new JsonObject { ["path"] = path, ["remote_path"] = "Other" }, "other"), Cancel);
        var export = await control.HandleAsync(Request("export_recovery", new JsonObject { ["root_id"] = running.Root.Id }, "export"), Cancel);
        release.SetResult();

        Assert.NotEqual(ResultClass.Refused, pause.Class);
        Assert.Equal("too_many_working", other.Error!.Code);
        Assert.Equal("too_many_working", export.Error!.Code);
    }

    /// <summary>A listing of the Trash with no key cannot be asked about again, so a Proton that does not answer ends it rather than holding its connection.</summary>
    [Theory]
    [InlineData("trash")]
    [InlineData("plan_purge")]
    public async Task AListingOfTheTrashWithNoKeyIsGivenUpWhenProtonDoesNotAnswer(string operation)
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place, new HangingTrash());
        var control = new DriverControl(running.Driver) { KeylessListingWithin = TimeSpan.FromMilliseconds(100) };

        var asked = control.HandleAsync(Request(operation, new JsonObject { ["root_id"] = running.Root.Id, ["node_ids"] = new JsonArray("vol~gone") }), Cancel);
        Assert.Same(asked, await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(10), Cancel)));
        var answer = await asked;

        Assert.Equal(ResultClass.Refused, answer.Class);
        Assert.Equal("listing_timed_out", answer.Error!.Code);
    }

    /// <summary>A listing of the Trash with a key is answered as still working and followed by it, however long Proton takes.</summary>
    [Theory]
    [InlineData("trash")]
    [InlineData("plan_purge")]
    public async Task AListingOfTheTrashWithAKeyIsAnsweredAsWorking(string operation)
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place, new HangingTrash());
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var control = new DriverControl(running.Driver) { AnswerWithin = TimeSpan.FromMilliseconds(100) };

        var asked = control.HandleAsync(Request(operation, new JsonObject { ["root_id"] = running.Root.Id, ["node_ids"] = new JsonArray("vol~gone") }, "listing"), ended.Token);
        var first = await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(10), Cancel));
        await ended.CancelAsync();
        Assert.Same(asked, first);
        var answer = await asked;

        Assert.Equal(ResultClass.Accepted, answer.Class);
        Assert.Equal("working", answer.Result!["state"]!.GetValue<string>());
    }

    /// <summary>A read of the account has no key to be followed by, so a Proton that does not answer ends it rather than holding its connection.</summary>
    [Fact]
    public async Task AReadOfTheAccountIsGivenUpWhenProtonDoesNotAnswer()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver, account: new HangingAccount()) { KeylessReadWithin = TimeSpan.FromMilliseconds(100) };

        var asked = control.HandleAsync(Request("account", null), Cancel);
        Assert.Same(asked, await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(10), Cancel)));
        var answer = await asked;

        Assert.Equal(ResultClass.Refused, answer.Class);
        Assert.Equal("account_unavailable", answer.Error!.Code);
    }

    /// <summary>A read of the shares has no key to be followed by, so a Proton that does not answer ends it rather than holding its connection.</summary>
    [Fact]
    public async Task AReadOfTheSharesIsGivenUpWhenProtonDoesNotAnswer()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var drive = new HangingDrive();
        var control = new DriverControl(running.Driver, remote: drive) { KeylessReadWithin = TimeSpan.FromMilliseconds(100) };

        var asked = control.HandleAsync(Request("shares", null), Cancel);
        Assert.Same(asked, await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(10), Cancel)));
        var answer = await asked;

        Assert.Equal(ResultClass.Refused, answer.Class);
        Assert.Equal("remote_unavailable", answer.Error!.Code);
    }

    private sealed class HangingAccount : IAccountReader
    {
        public async Task<AccountSummary> AccountAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("never reached");
        }
    }

    private sealed class HangingDrive : IRemoteDrive
    {
        public Task<RemoteEntry> MyFilesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public async IAsyncEnumerable<RemoteEntry> SharedWithMeAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        public IAsyncEnumerable<RemoteEntry> ChildrenAsync(string folderUid, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RemoteEntry> CreateFolderAsync(string parentUid, string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The bounds as numbers, since a test of each mechanism takes its bound from the code and so cannot notice it changing.</summary>
    [Fact]
    public async Task TheSocketsBoundsAreTheOnesStated()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver);

        Assert.Equal(4096, control.MostOutcomesKept);
        Assert.Equal(16L * 1024 * 1024, control.MostOutcomeBytesKept);
        Assert.Equal(256, control.MostWorking);
        Assert.Equal(TimeSpan.FromSeconds(25), control.KeylessPlanWithin);
        Assert.Equal(TimeSpan.FromMinutes(10), control.KeylessListingWithin);
        Assert.Equal(TimeSpan.FromSeconds(30), control.KeylessReadWithin);
        Assert.Equal(16, DiagnosticsExport.MostKept);
    }

    private sealed class HangingTrash : IRemoteTrash
    {
        public async Task<IReadOnlyList<TrashedObject>> ListAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("never reached");
        }

        public Task RestoreAsync(string nodeId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteForGoodAsync(IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Requests being worked on hold what they were sent, so a new one is refused once enough are under way, and one already under way can still be followed.</summary>
    [Fact]
    public async Task ARequestPastTheMostBeingWorkedOnIsRefused()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new DriverControl(running.Driver, async (_, _) =>
        {
            await release.Task;
            throw new InvalidOperationException("the test ends the wait");
        })
        {
            AnswerWithin = TimeSpan.FromMilliseconds(100),
            MostWorking = 1,
        };
        var path = Path.Combine(place.Container, "keyed");
        Directory.CreateDirectory(path);
        var arguments = new JsonObject { ["path"] = path, ["remote_path"] = "Keyed" };

        var first = await control.HandleAsync(Request("plan_add_root", (JsonObject)arguments.DeepClone(), "first"), Cancel);
        var followed = await control.HandleAsync(Request("plan_add_root", (JsonObject)arguments.DeepClone(), "first"), Cancel);
        var second = await control.HandleAsync(Request("plan_add_root", (JsonObject)arguments.DeepClone(), "second"), Cancel);
        release.SetResult();

        Assert.Equal("working", first.Result!["state"]!.GetValue<string>());
        Assert.Equal("working", followed.Result!["state"]!.GetValue<string>());
        Assert.Equal("too_many_working", second.Error!.Code);
    }

    /// <summary>A plan with a key is answered as still working and followed by it, however long it takes.</summary>
    [Fact]
    public async Task APlanWithAKeyIsAnsweredAsWorking()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new DriverControl(running.Driver, async (_, _) =>
        {
            await release.Task;
            throw new InvalidOperationException("the test ends the wait");
        })
        {
            AnswerWithin = TimeSpan.FromMilliseconds(100),
        };
        var path = Path.Combine(place.Container, "keyed");
        Directory.CreateDirectory(path);

        var asked = control.HandleAsync(Request("plan_add_root", new JsonObject { ["path"] = path, ["remote_path"] = "Keyed" }, "plan-key"), Cancel);
        var first = await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(10), Cancel));
        release.SetResult();
        Assert.Same(asked, first);
        var answer = await asked;

        Assert.Equal(ResultClass.Accepted, answer.Class);
        Assert.Equal("working", answer.Result!["state"]!.GetValue<string>());
    }

    public static TheoryData<string, string> WrongKinds => new()
    {
        { "operation", """{"operation_id":7}""" },
        { "operation", """{"operation_id":{"a":1}}""" },
        { "plan_rebind", """{"root_id":1,"path":7}""" },
        { "rebind", """{"root_id":1,"path":7,"plan_digest":"d"}""" },
        { "rebind", """{"root_id":1,"path":"/x","plan_digest":7}""" },
        { "plan_add_root", """{"path":7,"remote_path":"a"}""" },
        { "add_root", """{"path":7,"remote_path":"a","plan_digest":"d"}""" },
        { "add_root", """{"path":"/x","remote_path":"a","plan_digest":7}""" },
        { "remove_root", """{"root_id":1,"plan_digest":7}""" },
    };

    [Theory]
    [MemberData(nameof(WrongKinds))]
    public async Task AnArgumentOfTheWrongKindIsRefusedAsInvalid(string operation, string arguments)
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver, (_, _) => throw new InvalidOperationException("no remote read belongs to a refused request"));

        var answer = await control.HandleAsync(Request(operation, (JsonObject)JsonNode.Parse(arguments)!, "key"), Cancel);

        Assert.Equal(ResultClass.Refused, answer.Class);
        Assert.Equal("invalid_arguments", answer.Error!.Code);
    }

    /// <summary>No root has a negative identity, so naming one is an invalid request rather than an empty answer.</summary>
    [Theory]
    [InlineData("operations")]
    [InlineData("recovery")]
    public async Task ANegativeRootIdentityIsRefusedAsInvalid(string operation)
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver);

        var answer = await control.HandleAsync(Request(operation, new JsonObject { ["root_id"] = -1 }), Cancel);

        Assert.Equal(ResultClass.Refused, answer.Class);
        Assert.Equal("invalid_arguments", answer.Error!.Code);
    }
}
