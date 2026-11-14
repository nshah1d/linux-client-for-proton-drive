using System.Text.Json.Nodes;
using DriveLinux.Service.Control;
using DriveLinux.Sync;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// The explicit recovery decisions through the control socket: listing what the recovery area keeps, exporting it
/// without overwriting, discarding it only by exact name, restoring a conflict as a new object, rebinding through a plan
/// and its commit, and refusing anything aimed at a target that has moved on.
/// </summary>
public sealed class RecoveryActionTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>An export copies an entry out, never overwrites, and never writes into a root.</summary>
    [Fact]
    public async Task ExportCopiesAnEntryOutAndNeverOverwrites()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var entry = await KeptByAWebDeletionAsync(place, running);
        var exports = Path.Combine(place.Container, "exports");
        Directory.CreateDirectory(exports);

        var exported = await SendAsync(place, "export_recovery", Args(running, ("entry_id", entry), ("destination", exports)), "export-1");
        await File.WriteAllTextAsync(Path.Combine(exports, "a.txt"), "changed by someone", Cancel);
        var again = await SendAsync(place, "export_recovery", Args(running, ("entry_id", entry), ("destination", exports)), "export-2");
        var intoRoot = await SendAsync(place, "export_recovery", Args(running, ("entry_id", entry), ("destination", running.RootPath)), "export-3");

        Assert.Equal(ResultClass.Accepted, exported.Class);
        Assert.Equal("completed", exported.Result!["state"]!.GetValue<string>());
        Assert.Equal((ResultClass.Failed, true), (again.Class, again.Result!["result"]!.GetValue<string>().StartsWith("destination_occupied", StringComparison.Ordinal)));
        Assert.Equal("changed by someone", await File.ReadAllTextAsync(Path.Combine(exports, "a.txt"), Cancel));
        Assert.StartsWith("destination_inside_root", intoRoot.Result!["result"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Single(running.Driver.LocalClient(running.Root.Id).Recoveries.Entries());
    }

    /// <summary>A discard needs the entry's exact original path, and removes the entry only then.</summary>
    [Fact]
    public async Task DiscardNeedsTheExactEntryAndRemovesOnlyIt()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var entry = await KeptByAWebDeletionAsync(place, running);

        var wrong = await SendAsync(place, "discard_recovery", Args(running, ("entry_id", entry), ("original_path", "b.txt")), "discard-1");
        Assert.StartsWith("stale_target", wrong.Result!["result"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Single(running.Driver.LocalClient(running.Root.Id).Recoveries.Entries());

        var right = await SendAsync(place, "discard_recovery", Args(running, ("entry_id", entry), ("original_path", "a.txt")), "discard-2");
        Assert.Equal("completed", right.Result!["state"]!.GetValue<string>());
        Assert.Empty(running.Driver.LocalClient(running.Root.Id).Recoveries.Entries());
    }

    /// <summary>A conflict's bytes return as a new object, once; a second resolution is refused.</summary>
    [Fact]
    public async Task ConflictRestoredReturnsAsANewObjectOnce()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        await File.WriteAllTextAsync(Path.Combine(running.RootPath, "a.txt"), "edited before the web deletion arrived", Cancel);
        running.WebDelete("a.txt");
        await running.PassAsync();
        var conflict = Assert.Single(running.Driver.Journal.Conflicts.Open(running.Root.Id));
        Assert.False(File.Exists(Path.Combine(running.RootPath, "a.txt")));

        var arguments = new JsonObject { ["root_id"] = running.Root.Id, ["conflict_id"] = conflict.Id, ["action"] = "restore" };
        var restored = await SendAsync(place, "resolve_conflict", arguments, "resolve-1");
        var twice = await SendAsync(place, "resolve_conflict", (JsonObject)arguments.DeepClone(), "resolve-2");
        Assert.Equal(RootState.UpToDate, Assert.Single(await running.PassAsync()).State);

        Assert.Equal("completed", restored.Result!["state"]!.GetValue<string>());
        Assert.StartsWith("stale_target", twice.Result!["result"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("edited before the web deletion arrived", await File.ReadAllTextAsync(Path.Combine(running.RootPath, "a.txt"), Cancel));
        var uploaded = running.Tree.FindPath(running.Tree.Root, "a.txt");
        Assert.NotNull(uploaded);
        Assert.NotEqual(conflict.RemoteNodeId, uploaded.Id);
        Assert.Empty(running.Driver.Journal.Conflicts.Open(running.Root.Id));
    }

    /// <summary>
    /// A rebinding is planned, then committed against the plan's digest; a plan whose facts
    /// have changed fails without changing anything, and a path that cannot be bound is refused at planning.
    /// </summary>
    [Fact]
    public async Task RebindingIsPlannedThenCommittedAndAStalePlanChangesNothing()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);
        var rootId = running.Root.Id;
        var elsewhere = Path.Combine(place.Container, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "a.txt"), "a", Cancel);

        var stalePlan = await SendAsync(place, "plan_rebind", new JsonObject { ["root_id"] = rootId, ["path"] = elsewhere }, key: null);
        await SendAsync(place, "pause", new JsonObject { ["root_id"] = rootId }, "pause-1");
        var stale = await SendAsync(place, "rebind", RebindArgs(rootId, elsewhere, stalePlan), "rebind-1");
        Assert.StartsWith("stale_plan", stale.Result!["result"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(running.RootPath, running.Root.Binding.Path);

        var missing = await SendAsync(place, "plan_rebind", new JsonObject { ["root_id"] = rootId, ["path"] = Path.Combine(place.Container, "nowhere") }, key: null);
        Assert.Equal((ResultClass.Refused, "rebind_refused"), (missing.Class, missing.Error!.Code));

        var plan = await SendAsync(place, "plan_rebind", new JsonObject { ["root_id"] = rootId, ["path"] = elsewhere }, key: null);
        var committed = await SendAsync(place, "rebind", RebindArgs(rootId, elsewhere, plan), "rebind-2");

        Assert.Equal("completed", committed.Result!["state"]!.GetValue<string>());
        Assert.Equal(elsewhere, running.Root.Binding.Path);
        Assert.NotEqual(plan.Result!["plan"]!["current_epoch"]!.GetValue<string>(), running.Root.Epoch);
    }

    /// <summary>Requests aimed at an entry or conflict that does not exist are refused, changing nothing.</summary>
    [Fact]
    public async Task RequestsAimedAtNothingAreRefused()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await using var server = Serve(place, running);

        var export = await SendAsync(place, "export_recovery", Args(running, ("entry_id", "no-such-entry"), ("destination", place.Container)), "export-1");
        var resolve = await SendAsync(place, "resolve_conflict", new JsonObject { ["root_id"] = running.Root.Id, ["conflict_id"] = 999, ["action"] = "restore" }, "resolve-1");
        var unknownRoot = await SendAsync(place, "pause", new JsonObject { ["root_id"] = 99 }, "pause-1");

        Assert.StartsWith("unknown_entry", export.Result!["result"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.StartsWith("stale_target", resolve.Result!["result"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal((ResultClass.Refused, "unknown_root"), (unknownRoot.Class, unknownRoot.Error!.Code));
        Assert.False(running.Root.Paused);
    }

    /// <summary>Deletes a.txt on the web and lets the engine keep the local copy in the recovery area; returns the entry.</summary>
    private static async Task<string> KeptByAWebDeletionAsync(Place place, RunningDriver running)
    {
        running.WebDelete("a.txt");
        await running.PassAsync();
        var listed = await SendAsync(place, "recovery", new JsonObject { ["root_id"] = running.Root.Id }, key: null);
        var entry = Assert.Single(listed.Result!.AsArray());
        Assert.Equal("a.txt", entry!["manifest"]!["original_path"]!.GetValue<string>());
        return entry["id"]!.GetValue<string>();
    }

    private static JsonObject Args(RunningDriver running, params (string Name, string Value)[] values)
    {
        var args = new JsonObject { ["root_id"] = running.Root.Id };
        foreach (var (name, value) in values)
        {
            args[name] = value;
        }

        return args;
    }

    private static JsonObject RebindArgs(int rootId, string path, ControlResponse plan) =>
        new() { ["root_id"] = rootId, ["path"] = path, ["plan_digest"] = plan.Result!["digest"]!.GetValue<string>() };

    private static ControlServer Serve(Place place, RunningDriver running)
    {
        var server = new ControlServer(place.Socket("control"), new DriverControl(running.Driver), new Redactor(), Owner());
        server.Start();
        return server;
    }

    private static Task<ControlResponse> SendAsync(Place place, string operation, JsonObject? arguments, string? key) =>
        CommandClient.SendAsync(place.Socket("control"), new ControlRequest(Protocol.Version, Guid.NewGuid().ToString("N"), operation, key, arguments, "test"), TimeSpan.FromSeconds(30), Cancel);

    private static uint Owner() =>
        uint.Parse(File.ReadLines("/proc/self/status").First(line => line.StartsWith("Uid:", StringComparison.Ordinal)).Split('\t', StringSplitOptions.RemoveEmptyEntries)[2], System.Globalization.CultureInfo.InvariantCulture);
}
