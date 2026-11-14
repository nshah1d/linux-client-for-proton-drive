using System.Text.Json.Nodes;
using DriveLinux.Service.Control;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// Adding and removing roots through the control layer the socket uses: plans that change nothing, commits against
/// their digests, and the refusals a caller sees for a folder that cannot be found or a request that is incomplete.
/// </summary>
public sealed class RootOperationTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Through the control layer, a planned removal commits, the root leaves status, and inspection lists it as retired.</summary>
    [Fact]
    public async Task RootIsRemovedByPlanAndCommit()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var control = new DriverControl(running.Driver);
        var rootId = running.Root.Id;

        var plan = await control.HandleAsync(Request("plan_remove_root", new JsonObject { ["root_id"] = rootId }), Cancel);
        var digest = plan.Result!["digest"]!.GetValue<string>();
        var keyless = await control.HandleAsync(Request("remove_root", new JsonObject { ["root_id"] = rootId, ["plan_digest"] = digest }), Cancel);
        var removed = await control.HandleAsync(Request("remove_root", new JsonObject { ["root_id"] = rootId, ["plan_digest"] = digest }, "remove-1"), Cancel);
        var status = await control.HandleAsync(Request("status", null), Cancel);
        var retired = await control.HandleAsync(Request("retired_roots", null), Cancel);

        Assert.Equal(ResultClass.Completed, plan.Class);
        Assert.Equal(running.RootPath, plan.Result["plan"]!["path"]!.GetValue<string>());
        Assert.Equal((ResultClass.Refused, "idempotency_key_required"), (keyless.Class, keyless.Error!.Code));
        Assert.Equal((ResultClass.Accepted, "completed"), (removed.Class, removed.Result!["state"]!.GetValue<string>()));
        Assert.Empty(status.Result!.AsArray());
        Assert.Equal(rootId, Assert.Single(retired.Result!.AsArray())!["id"]!.GetValue<int>());
        Assert.True(File.Exists(Path.Combine(running.RootPath, "a.txt")));
    }

    /// <summary>Adding a root names exactly one remote folder, and one the resolver cannot find is refused with nothing planned.</summary>
    [Fact]
    public async Task AddingARootNeedsAFolderTheResolverFinds()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var withoutRemote = new DriverControl(running.Driver);
        var resolving = new DriverControl(running.Driver, (_, _) => Task.FromResult(new RemoteFolderTarget(null, null, [], null)));
        var path = Path.Combine(place.Container, "second");
        Directory.CreateDirectory(path);

        var both = await resolving.HandleAsync(Request("plan_add_root", new JsonObject { ["path"] = path, ["remote_path"] = "a", ["shared_name"] = "b" }), Cancel);
        var unavailable = await withoutRemote.HandleAsync(Request("plan_add_root", new JsonObject { ["path"] = path, ["remote_path"] = "Second" }), Cancel);
        var missing = await resolving.HandleAsync(Request("plan_add_root", new JsonObject { ["path"] = path, ["remote_path"] = "Second" }), Cancel);

        Assert.Equal((ResultClass.Refused, "invalid_arguments"), (both.Class, both.Error!.Code));
        Assert.Equal((ResultClass.Refused, "remote_unavailable"), (unavailable.Class, unavailable.Error!.Code));
        Assert.Equal((ResultClass.Refused, "remote_folder_not_found"), (missing.Class, missing.Error!.Code));
        Assert.Single(running.Registry.Roots());
    }

    /// <summary>
    /// A root added by a remote path whose folder does not exist yet is planned as the folders to create, and planning
    /// creates nothing; the commit creates them once, beneath the folder the path reaches, and registers the root against
    /// the folder made; the same key again changes nothing, and without a creator the path is not found.
    /// </summary>
    [Fact]
    public async Task ARootIsAddedIntoAFolderTheCommitCreates()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await RemoveTheRootAsync(running);
        var created = new List<(string Under, string[] Names)>();
        var made = false;
        RemoteFolderResolver resolve = (_, _) => Task.FromResult(made
            ? new RemoteFolderTarget("made-folder", null, [], null)
            : new RemoteFolderTarget(null, "my-files", ["Vault", "Notes"], null));
        var control = new DriverControl(running.Driver, resolve, createRemote: (under, names, _) =>
        {
            created.Add((under, [.. names]));
            made = true;
            return Task.FromResult("made-folder");
        });
        var withoutCreator = new DriverControl(running.Driver, resolve);
        var path = Path.Combine(place.Container, "vault");
        Directory.CreateDirectory(path);
        var arguments = new JsonObject { ["path"] = path, ["remote_path"] = "Vault/Notes" };

        var notFound = await withoutCreator.HandleAsync(Request("plan_add_root", (JsonObject)arguments.DeepClone()), Cancel);
        var plan = await control.HandleAsync(Request("plan_add_root", (JsonObject)arguments.DeepClone()), Cancel);
        var planned = (created.Count, running.Registry.Roots().Count);
        var commit = (JsonObject)arguments.DeepClone();
        commit["plan_digest"] = plan.Result!["digest"]!.GetValue<string>();
        var added = await control.HandleAsync(Request("add_root", (JsonObject)commit.DeepClone(), "add-vault"), Cancel);
        var again = await control.HandleAsync(Request("add_root", (JsonObject)commit.DeepClone(), "add-vault"), Cancel);

        Assert.Equal((ResultClass.Refused, "remote_folder_not_found"), (notFound.Class, notFound.Error!.Code));
        Assert.Equal(ResultClass.Completed, plan.Class);
        var create = plan.Result["plan"]!["remote_create"]!;
        Assert.Equal("my-files", create["under"]!.GetValue<string>());
        Assert.Equal(["Vault", "Notes"], create["names"]!.AsArray().Select(name => name!.GetValue<string>()));
        Assert.Equal((0, 0), planned);
        Assert.Equal((ResultClass.Accepted, "completed"), (added.Class, added.Result!["state"]!.GetValue<string>()));
        Assert.Equal(added.Result["operation_id"]!.GetValue<string>(), again.Result!["operation_id"]!.GetValue<string>());
        var (under, names) = Assert.Single(created);
        Assert.Equal("my-files", under);
        Assert.Equal(["Vault", "Notes"], names);
        var root = Assert.Single(running.Registry.Roots());
        Assert.Equal(("made-folder", path), (root.RemoteRootId, root.Binding.Path));
    }

    /// <summary>
    /// A folder to create beneath another root's remote folder is refused at the plan, with nothing created, and a
    /// lookup's own refusal reaches the caller in its words.
    /// </summary>
    [Fact]
    public async Task AFolderToCreateInsideARootsFolderIsRefused()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var created = 0;
        var inside = new DriverControl(running.Driver, (_, _) => Task.FromResult(new RemoteFolderTarget(null, running.Root.RemoteRootId, ["Inner"], null)),
            createRemote: (_, _, _) => Task.FromResult($"made-{++created}"));
        var refusing = new DriverControl(running.Driver, (_, _) => Task.FromResult(new RemoteFolderTarget(null, null, [], "Notes in My files is a file, not a folder")),
            createRemote: (_, _, _) => Task.FromResult($"made-{++created}"));
        var path = Path.Combine(place.Container, "second");
        Directory.CreateDirectory(path);

        var nested = await inside.HandleAsync(Request("plan_add_root", new JsonObject { ["path"] = path, ["remote_path"] = "remote/Inner" }), Cancel);
        var refused = await refusing.HandleAsync(Request("plan_add_root", new JsonObject { ["path"] = path, ["remote_path"] = "Notes" }), Cancel);

        Assert.Equal((ResultClass.Refused, "add_refused"), (nested.Class, nested.Error!.Code));
        Assert.Contains("would be inside the folder that syncs with", nested.Error.Message, StringComparison.Ordinal);
        Assert.Equal((ResultClass.Refused, "remote_folder_refused", "Notes in My files is a file, not a folder"), (refused.Class, refused.Error!.Code, refused.Error.Message));
        Assert.Equal(0, created);
        Assert.Single(running.Registry.Roots());
    }

    /// <summary>
    /// A root added as My files itself, with exclusion rules, is planned against My files' identity with the rules in
    /// the plan, registered against it by the commit, and runs with the rules in force; a commit naming other rules is a
    /// stale plan that registers nothing. That the first pass leaves out what the rules name is proved in the driver's
    /// own tests, where each root has a remote of its own.
    /// </summary>
    [Fact]
    public async Task ARootIsAddedAsMyFilesWithItsRules()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await RemoveTheRootAsync(running);
        var control = new DriverControl(running.Driver, (arguments, _) => Task.FromResult(arguments["my_files"] is not null
            ? new RemoteFolderTarget("my-files", null, [], null)
            : new RemoteFolderTarget(null, null, [], null)));
        var path = Path.Combine(place.Container, "top");
        Directory.CreateDirectory(Path.Combine(path, "Excluded"));
        var arguments = new JsonObject { ["path"] = path, ["my_files"] = true, ["rules"] = new JsonArray("/Excluded/") };

        var stalePlan = await control.HandleAsync(Request("plan_add_root", (JsonObject)arguments.DeepClone()), Cancel);
        var other = (JsonObject)arguments.DeepClone();
        other["rules"] = new JsonArray("/Other/");
        other["plan_digest"] = stalePlan.Result!["digest"]!.GetValue<string>();
        var stale = await control.HandleAsync(Request("add_root", other, "add-other"), Cancel);
        var registeredAfterStale = running.Registry.Roots().Count;

        var plan = await control.HandleAsync(Request("plan_add_root", (JsonObject)arguments.DeepClone()), Cancel);
        var commit = (JsonObject)arguments.DeepClone();
        commit["plan_digest"] = plan.Result!["digest"]!.GetValue<string>();
        var added = await control.HandleAsync(Request("add_root", commit, "add-top"), Cancel);

        Assert.Equal((ResultClass.Failed, "failed"), (stale.Class, stale.Result!["state"]!.GetValue<string>()));
        Assert.StartsWith("stale_plan", stale.Result["result"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(0, registeredAfterStale);
        Assert.Equal(ResultClass.Completed, plan.Class);
        Assert.Equal("my-files", plan.Result!["plan"]!["remote_root_id"]!.GetValue<string>());
        Assert.Equal(["/Excluded/"], plan.Result["plan"]!["exclusions"]!.AsArray().Select(rule => rule!.GetValue<string>()));
        Assert.Equal((ResultClass.Accepted, "completed"), (added.Class, added.Result!["state"]!.GetValue<string>()));
        var root = Assert.Single(running.Registry.Roots());
        Assert.Equal(("my-files", path), (root.RemoteRootId, root.Binding.Path));
        var inForce = await control.HandleAsync(Request("exclusions", new JsonObject { ["root_id"] = root.Id }), Cancel);
        Assert.Equal(["/Excluded/"], inForce.Result!.AsArray().Select(rule => rule!.GetValue<string>()));
    }

    /// <summary>
    /// My files is chosen only by my_files set to true and never beside another way of naming a folder, and rules that
    /// are not a list of patterns, or that hold a refused pattern, are refused; nothing is looked up or registered.
    /// </summary>
    [Fact]
    public async Task MyFilesIsChosenOnlyByNameAndAnAdditionsRulesAreChecked()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        var lookups = 0;
        var control = new DriverControl(running.Driver, (_, _) =>
        {
            lookups++;
            return Task.FromResult(new RemoteFolderTarget("my-files", null, [], null));
        });
        var path = Path.Combine(place.Container, "second");
        Directory.CreateDirectory(path);
        JsonObject With(Action<JsonObject> fill)
        {
            var arguments = new JsonObject { ["path"] = path };
            fill(arguments);
            return arguments;
        }

        JsonObject[] invalid =
        [
            With(arguments => arguments["my_files"] = false),
            With(arguments => arguments["my_files"] = "true"),
            With(arguments => arguments["my_files"] = 1),
            With(arguments => { arguments["my_files"] = true; arguments["remote_path"] = "Vault"; }),
            With(arguments => { arguments["my_files"] = true; arguments["shared_name"] = "Shared"; }),
            With(_ => { }),
            With(arguments => { arguments["my_files"] = true; arguments["rules"] = "/Excluded/"; }),
            With(arguments => { arguments["my_files"] = true; arguments["rules"] = new JsonArray(1); }),
        ];
        foreach (var arguments in invalid)
        {
            var answer = await control.HandleAsync(Request("plan_add_root", arguments), Cancel);
            Assert.Equal((ResultClass.Refused, "invalid_arguments"), (answer.Class, answer.Error!.Code));
        }

        var refusedRule = await control.HandleAsync(Request("plan_add_root", With(arguments => { arguments["my_files"] = true; arguments["rules"] = new JsonArray("../outside"); })), Cancel);

        Assert.Equal((ResultClass.Refused, "invalid_rule"), (refusedRule.Class, refusedRule.Error!.Code));
        Assert.Equal(0, lookups);
        Assert.Single(running.Registry.Roots());
    }

    /// <summary>
    /// An addition that outlasts the bound, its remote folder still being created, is answered within the bound as still
    /// working and goes on without its caller; the same request asked again follows it, still working while it runs and
    /// then the completed operation, and the root is registered against the folder made.
    /// </summary>
    [Fact]
    public async Task AnAdditionThatOutlastsTheBoundIsAnsweredAsWorkingAndFollowedByItsKey()
    {
        using var place = new Place();
        await using var running = await RunningDriver.StartAsync(place);
        await RemoveTheRootAsync(running);
        var made = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new DriverControl(running.Driver, (_, _) => Task.FromResult(new RemoteFolderTarget(null, "my-files", ["Slow"], null)), createRemote: (_, _, _) => made.Task)
        {
            AnswerWithin = TimeSpan.FromMilliseconds(200),
        };
        var path = Path.Combine(place.Container, "slow");
        Directory.CreateDirectory(path);
        var arguments = new JsonObject { ["path"] = path, ["remote_path"] = "Slow" };
        var plan = await control.HandleAsync(Request("plan_add_root", (JsonObject)arguments.DeepClone()), Cancel);
        var commit = (JsonObject)arguments.DeepClone();
        commit["plan_digest"] = plan.Result!["digest"]!.GetValue<string>();

        var first = control.HandleAsync(Request("add_root", (JsonObject)commit.DeepClone(), "add-slow"), Cancel);
        try
        {
            Assert.Same(first, await Task.WhenAny(first, Task.Delay(TimeSpan.FromSeconds(5), Cancel)));
            var asked = await control.HandleAsync(Request("add_root", (JsonObject)commit.DeepClone(), "add-slow"), Cancel);
            made.SetResult("slow-folder");
            ControlResponse followed;
            do
            {
                followed = await control.HandleAsync(Request("add_root", (JsonObject)commit.DeepClone(), "add-slow"), Cancel);
            }
            while (followed.Result?["state"]?.GetValue<string>() == "working");

            Assert.Equal((ResultClass.Accepted, "working"), ((await first).Class, (await first).Result!["state"]!.GetValue<string>()));
            Assert.Equal((ResultClass.Accepted, "working"), (asked.Class, asked.Result!["state"]!.GetValue<string>()));
            Assert.Equal((ResultClass.Accepted, "completed"), (followed.Class, followed.Result!["state"]!.GetValue<string>()));
            var root = Assert.Single(running.Registry.Roots());
            Assert.Equal(("slow-folder", path), (root.RemoteRootId, root.Binding.Path));
        }
        finally
        {
            made.TrySetResult("slow-folder");
        }
    }

    private static async Task RemoveTheRootAsync(RunningDriver running)
    {
        var control = new DriverControl(running.Driver);
        var plan = await control.HandleAsync(Request("plan_remove_root", new JsonObject { ["root_id"] = running.Root.Id }), Cancel);
        var removed = await control.HandleAsync(Request("remove_root", new JsonObject { ["root_id"] = running.Root.Id, ["plan_digest"] = plan.Result!["digest"]!.GetValue<string>() }, "remove"), Cancel);
        Assert.Equal("completed", removed.Result!["state"]!.GetValue<string>());
    }

    private static ControlRequest Request(string operation, JsonObject? arguments, string? key = null) =>
        new(Protocol.Version, Guid.NewGuid().ToString("N"), operation, key, arguments, "test");
}
