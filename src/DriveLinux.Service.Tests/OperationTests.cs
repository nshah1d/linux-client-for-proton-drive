using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Service.Control;
using DriveLinux.Sync;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// Admitted operations through the control socket: durable identity and idempotent retries, acceptance distinct from
/// completion, progress read after the caller has gone, pause and resume during work, ordering of competing callers,
/// truthful cancellation and operations that outlive the service.
/// </summary>
public sealed class OperationTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A retried request returns the operation already admitted; a reused key for another request is refused.</summary>
    [Fact]
    public async Task RetryReturnsTheSameOperationAndAReusedKeyIsRefused()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var rootId = running.Root.Id;

        var first = await SendAsync(place, "reconcile", Args(rootId), "key-1");
        var again = await SendAsync(place, "reconcile", Args(rootId), "key-1");
        var reused = await SendAsync(place, "pause", Args(rootId), "key-1");
        var keyless = await SendAsync(place, "pause", Args(rootId), key: null);

        Assert.Equal(ResultClass.Accepted, first.Class);
        Assert.Equal("accepted", first.Result!["state"]!.GetValue<string>());
        Assert.Equal(first.Result["operation_id"]!.GetValue<string>(), again.Result!["operation_id"]!.GetValue<string>());
        Assert.Equal((ResultClass.Refused, "idempotency_conflict"), (reused.Class, reused.Error!.Code));
        Assert.Equal((ResultClass.Refused, "idempotency_key_required"), (keyless.Class, keyless.Error!.Code));
        Assert.Single(running.Driver.Journal.Operations.OfRoot(rootId));
        Assert.False(running.Root.Paused);
    }

    /// <summary>
    /// The runtime inspection reports the process's figures, after a collection when asked, and admits nothing. A second
    /// request to collect within the interval is answered without collecting and names when the next may, so no caller
    /// can stall the service by asking in a loop.
    /// </summary>
    [Fact]
    public async Task RuntimeInspectionReportsTheProcessAndAdmitsNothing()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var operations = running.Driver.Journal.Operations.Open().Count;

        var plain = await SendAsync(place, "runtime", arguments: null, key: null);
        var collected = await SendAsync(place, "runtime", new JsonObject { ["collect"] = true }, key: null);
        var again = await SendAsync(place, "runtime", new JsonObject { ["collect"] = true }, key: null);

        Assert.Equal((ResultClass.Completed, ResultClass.Completed, ResultClass.Completed), (plain.Class, collected.Class, again.Class));
        Assert.False(plain.Result!["collected"]!.GetValue<bool>());
        Assert.True(collected.Result!["collected"]!.GetValue<bool>());
        Assert.True(collected.Result!["managed_heap_bytes"]!.GetValue<long>() > 0);
        Assert.True(collected.Result!["threads"]!.GetValue<int>() > 0);
        Assert.False(again.Result!["collected"]!.GetValue<bool>());
        Assert.True(DateTimeOffset.Parse(again.Result!["next_collection_after"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) > DateTimeOffset.UtcNow);
        Assert.Equal(operations, running.Driver.Journal.Operations.Open().Count);
    }

    /// <summary>The work inspection reports each started root's work, in total and in its last pass, and admits nothing.</summary>
    [Fact]
    public async Task WorkInspectionReportsEachRootsWorkAndAdmitsNothing()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var operations = running.Driver.Journal.Operations.Open().Count;

        var answer = await SendAsync(place, "work", arguments: null, key: null);

        Assert.Equal(ResultClass.Completed, answer.Class);
        Assert.True(answer.Result!["process_cpu_milliseconds"]!.GetValue<long>() > 0);
        var root = Assert.Single(answer.Result!["roots"]!.AsArray())!;
        Assert.Equal(running.Root.Id, root["root_id"]!.GetValue<int>());
        Assert.True(root["total"]!["engine_passes"]!.GetValue<long>() > 0);
        Assert.True(root["last_pass"]!["stats"]!.GetValue<long>() > 0);
        Assert.Equal(operations, running.Driver.Journal.Operations.Open().Count);
    }

    /// <summary>A request whose answer was never read is not admitted twice when it is sent again.</summary>
    [Fact]
    public async Task RequestWhoseAnswerWasLostIsNotAdmittedTwice()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var rootId = running.Root.Id;

        using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(place.Socket("control")), Cancel);
            var line = JsonSerializer.Serialize(new ControlRequest(Protocol.Version, "lost", "pause", "pause-once", Args(rootId), "test"), Protocol.Json) + "\n";
            await socket.SendAsync(Encoding.UTF8.GetBytes(line), Cancel);
            await Until(() => running.Driver.Journal.Operations.OfRoot(rootId).Count == 1);
        }

        var retried = await SendAsync(place, "pause", Args(rootId), "pause-once");

        var operation = Assert.Single(running.Driver.Journal.Operations.OfRoot(rootId));
        Assert.Equal(operation.OperationId, retried.Result!["operation_id"]!.GetValue<string>());
        Assert.Equal("completed", retried.Result["state"]!.GetValue<string>());
    }

    /// <summary>A reconcile is accepted, not completed, and its outcome is read later by its identity.</summary>
    [Fact]
    public async Task ReconcileSettlesAfterTheCallerHasGone()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);

        var accepted = await SendAsync(place, "reconcile", Args(running.Root.Id), "reconcile-1");
        var operationId = accepted.Result!["operation_id"]!.GetValue<string>();
        Assert.Equal("accepted", accepted.Result["state"]!.GetValue<string>());

        await running.PassAsync();
        var later = await SendAsync(place, "operation", new JsonObject { ["operation_id"] = operationId }, key: null);

        Assert.Equal(ResultClass.Completed, later.Class);
        Assert.Equal("completed", later.Result!["state"]!.GetValue<string>());
        Assert.Contains("up to date", later.Result["result"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    /// <summary>
    /// A pause holds every change and every reconcile, visibly; a resume continues them; and
    /// a resume on storage that is not there does not get past the root check.
    /// </summary>
    [Fact]
    public async Task PauseHoldsWorkAndResumeNeverBypassesTheRootCheck()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var rootId = running.Root.Id;
        var effects = running.Remote.Effects.Count;

        await SendAsync(place, "pause", Args(rootId), "pause-1");
        await File.WriteAllTextAsync(Path.Combine(running.RootPath, "while-paused.txt"), "p", Cancel);
        var reconcile = await SendAsync(place, "reconcile", Args(rootId), "reconcile-1");
        Assert.Equal(RootState.Paused, Assert.Single(await running.PassAsync()).State);
        Assert.Equal(effects, running.Remote.Effects.Count);
        Assert.Equal(OperationState.Blocked, running.Driver.Journal.Operations.Find(reconcile.Result!["operation_id"]!.GetValue<string>())!.State);

        var away = running.RootPath + ".away";
        Directory.Move(running.RootPath, away);
        var resumed = await SendAsync(place, "resume", Args(rootId), "resume-1");
        Assert.Equal("completed", resumed.Result!["state"]!.GetValue<string>());
        Assert.Equal(RootState.SourceUnavailable, Assert.Single(await running.PassAsync()).State);
        Assert.Equal(effects, running.Remote.Effects.Count);

        Directory.Move(away, running.RootPath);
        Assert.Equal(RootState.UpToDate, Assert.Single(await running.PassAsync()).State);
        Assert.NotNull(running.Tree.FindPath(running.Tree.Root, "while-paused.txt"));
        Assert.Equal(OperationState.Completed, running.Driver.Journal.Operations.Find(reconcile.Result["operation_id"]!.GetValue<string>())!.State);
    }

    /// <summary>
    /// A pause that arrives in the middle of a pass lets transfers already under way finish and
    /// sends nothing new, and the rest follows a resume.
    /// </summary>
    [Fact]
    public async Task PauseInTheMiddleOfAPassSendsNothingNew()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var rootId = running.Root.Id;
        var paused = false;
        running.Remote.FailBeforeCommit = (operation, path) =>
        {
            if (operation == "create-file" && !paused)
            {
                paused = true;
                running.Driver.Admit("pause", rootId, "pause-mid", "{}", "test", expectedGeneration: null);
                File.WriteAllText(Path.Combine(running.RootPath, "after-pause.txt"), "late");
            }

            return null;
        };

        var planned = Enumerable.Range(0, 10).Select(index => $"planned-{index}.txt").ToArray();
        foreach (var name in planned)
        {
            await File.WriteAllTextAsync(Path.Combine(running.RootPath, name), name, Cancel);
        }

        var status = Assert.Single(await running.PassAsync());

        // Transfers already under way when the pause arrived finish; the rest of the pass's planned uploads are refused.
        Assert.Equal(RootState.Paused, status.State);
        Assert.InRange(planned.Count(name => running.Tree.FindPath(running.Tree.Root, name) is not null), 1, planned.Length - 1);
        Assert.Null(running.Tree.FindPath(running.Tree.Root, "after-pause.txt"));
        Assert.Equal(RootState.Paused, Assert.Single(await running.PassAsync()).State);
        Assert.Null(running.Tree.FindPath(running.Tree.Root, "after-pause.txt"));

        running.Driver.Admit("resume", rootId, "resume-mid", "{}", "test", expectedGeneration: null);
        Assert.Equal(RootState.UpToDate, Assert.Single(await running.PassAsync()).State);
        Assert.NotNull(running.Tree.FindPath(running.Tree.Root, "after-pause.txt"));
        Assert.All(planned, name => Assert.NotNull(running.Tree.FindPath(running.Tree.Root, name)));
    }

    /// <summary>A caller acting on a generation the root has left is refused, and competing callers are ordered.</summary>
    [Fact]
    public async Task StaleGenerationsAreRefusedAndCompetingCallersAreOrdered()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var rootId = running.Root.Id;

        var generation = running.Driver.Journal.Operations.Generation(rootId);
        var first = await SendAsync(place, "pause", Args(rootId, generation), "first");
        var stale = await SendAsync(place, "resume", Args(rootId, generation), "stale");
        Assert.Equal(ResultClass.Accepted, first.Class);
        Assert.Equal((ResultClass.Refused, "stale_generation"), (stale.Class, stale.Error!.Code));
        Assert.True(running.Root.Paused);

        var competing = await Task.WhenAll(Enumerable.Range(0, 12).Select(index => SendAsync(place, index % 2 == 0 ? "resume" : "pause", Args(rootId), $"competing-{index}")));

        Assert.All(competing, answer => Assert.Equal(ResultClass.Accepted, answer.Class));
        var generations = competing.Select(answer => answer.Result!["generation"]!.GetValue<long>()).Order().ToArray();
        Assert.Equal(Enumerable.Range((int)generation + 2, 12).Select(value => (long)value), generations);
        var last = running.Driver.Journal.Operations.OfRoot(rootId)[0];
        Assert.Equal(last.Kind == "pause", running.Root.Paused);
    }

    /// <summary>
    /// A staleness fence sent as a string, a fraction, a boolean or an object is refused before anything is admitted, at
    /// every operation that takes one, rather than read as no fence; an absent or null fence is no precondition.
    /// </summary>
    [Fact]
    public async Task AFenceOfTheWrongTypeIsRefusedRatherThanDropped()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var rootId = running.Root.Id;
        var stale = running.Driver.Journal.Operations.Generation(rootId);
        Assert.Equal(ResultClass.Accepted, (await SendAsync(place, "reconcile", Args(rootId), "move-on")).Class);

        JsonNode?[] wrong = [JsonValue.Create(stale.ToString(System.Globalization.CultureInfo.InvariantCulture)), JsonValue.Create(stale + 0.5), JsonValue.Create(true), new JsonObject()];
        var index = 0;
        foreach (var fence in wrong)
        {
            foreach (var (operation, extra) in new (string, JsonObject)[] { ("pause", new JsonObject()), ("set_exclusions", new JsonObject { ["rules"] = new JsonArray() }), ("mint_purge_ticket", new JsonObject()) })
            {
                var args = Args(rootId);
                foreach (var (name, value) in extra)
                {
                    args[name] = value?.DeepClone();
                }

                args["expected_generation"] = fence?.DeepClone();
                var answer = await SendAsync(place, operation, args, $"wrong-{index++}");
                Assert.Equal(ResultClass.Refused, answer.Class);
                Assert.Equal("invalid_arguments", answer.Error!.Code);
                Assert.Contains("expected_generation", answer.Error.Message, StringComparison.Ordinal);
            }
        }

        Assert.False(running.Root.Paused);
        var unfenced = Args(rootId);
        unfenced["expected_generation"] = null;
        Assert.Equal(ResultClass.Accepted, (await SendAsync(place, "pause", unfenced, "null-fence")).Class);
        Assert.True(running.Root.Paused);
    }

    /// <summary>A cancellation says what it stopped and rolls nothing back; cancelling a finished operation changes nothing.</summary>
    [Fact]
    public async Task CancellationIsTruthfulAndRollsNothingBack()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var rootId = running.Root.Id;

        var reconcile = await SendAsync(place, "reconcile", Args(rootId), "reconcile-1");
        var operationId = reconcile.Result!["operation_id"]!.GetValue<string>();
        var cancel = await SendAsync(place, "cancel", new JsonObject { ["root_id"] = rootId, ["operation_id"] = operationId }, "cancel-1");
        await running.PassAsync();
        var paused = await SendAsync(place, "pause", Args(rootId), "pause-1");
        var cancelFinished = await SendAsync(place, "cancel", new JsonObject { ["root_id"] = rootId, ["operation_id"] = paused.Result!["operation_id"]!.GetValue<string>() }, "cancel-2");

        var cancelled = running.Driver.Journal.Operations.Find(operationId)!;
        Assert.Equal(OperationState.Cancelled, cancelled.State);
        Assert.Contains("nothing was undone", cancelled.Result, StringComparison.Ordinal);
        Assert.Equal("completed", cancel.Result!["state"]!.GetValue<string>());
        Assert.Contains("Nothing was cancelled", cancelFinished.Result!["result"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(running.Root.Paused);
        Assert.NotNull(running.Tree.FindPath(running.Tree.Root, "a.txt"));
    }

    /// <summary>
    /// Operations outlive the service, a key used before the restart still returns its
    /// operation, and a pause admitted but never applied before a stop is applied when the service starts.
    /// </summary>
    [Fact]
    public async Task OperationsOutliveTheServiceAndAnUnappliedPauseIsApplied()
    {
        using var place = new Place();
        var running = await RunningDriver.StartAsync(place);
        var rootId = running.Root.Id;
        var before = running.Driver.Admit("reconcile", rootId, "old-key", "{\"root_id\":1}", "test", expectedGeneration: null);
        var admittedOnly = running.Driver.Journal.Operations.Admit("pause", rootId, "admitted-only", "{\"root_id\":1}", "test", expectedGeneration: null, DateTimeOffset.UtcNow);
        Assert.False(running.Root.Paused);

        running = await running.RestartAsync();
        await using (running)
        {
            var again = running.Driver.Admit("reconcile", rootId, "old-key", "{\"root_id\":1}", "test", expectedGeneration: null);
            Assert.Equal(before.OperationId, again.OperationId);
            Assert.True(running.Root.Paused);
            Assert.Equal(OperationState.Completed, running.Driver.Journal.Operations.Find(admittedOnly.Operation.OperationId)!.State);
        }
    }

    private static JsonObject Args(int rootId, long? expectedGeneration = null)
    {
        var args = new JsonObject { ["root_id"] = rootId };
        if (expectedGeneration is { } generation)
        {
            args["expected_generation"] = generation;
        }

        return args;
    }

    private static ControlServer Serve(Place place, RunningDriver running)
    {
        var server = new ControlServer(place.Socket("control"), new DriverControl(running.Driver), new Redactor(), Owner());
        server.Start();
        return server;
    }

    private static Task<ControlResponse> SendAsync(Place place, string operation, JsonObject? arguments, string? key) =>
        CommandClient.SendAsync(place.Socket("control"), new ControlRequest(Protocol.Version, Guid.NewGuid().ToString("N"), operation, key, arguments, "test"), TimeSpan.FromSeconds(30), Cancel);

    /// <summary>
    /// Waits for a condition the service brings about, failing only if it never holds. The wait ends the moment it holds,
    /// so a ceiling a minute out costs nothing when the service works and never fails correct work on a loaded machine.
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
}
