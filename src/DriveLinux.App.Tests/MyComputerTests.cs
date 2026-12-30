using System.Globalization;
using System.Text.Json.Nodes;
using DriveLinux.App.Service;
using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// My computer over a recording stand-in service: the folders follow each status read, a pause carries its end and a
/// key, a removal and an addition commit against their plan's digest only once confirmed, and what the service refuses
/// reaches the person through a dialog.
/// </summary>
public sealed class MyComputerTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test zone", TimeSpan.FromHours(2), "Test zone", "Test zone");
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 8, 30, 0, TimeSpan.Zero);

    /// <summary>Folders are added and removed by root as status names them, and a folder that stays is updated in place.</summary>
    [Fact]
    public void FoldersFollowTheStatus()
    {
        var page = Page();

        page.Update(Status(Root(2), Root(1)));
        Assert.Equal([2, 1], page.Folders.Select(folder => folder.RootId).ToArray());
        Assert.True(page.HasFolders);
        var first = page.Folders[0];

        page.Update(Status(Root(2, "pending"), Root(1)));
        Assert.Same(first, page.Folders[0]);
        Assert.Equal("Syncing", page.Folders[0].StateText);

        page.Update(Status(Root(1)));
        Assert.Equal([1], page.Folders.Select(folder => folder.RootId).ToArray());

        page.Update([]);
        Assert.Empty(page.Folders);
        Assert.False(page.HasFolders);
    }

    /// <summary>A pause sends the root and its end under a key, an indefinite pause sends no end, and a resume sends the root alone.</summary>
    [Fact]
    public async Task PauseSendsItsEndWithAKeyAndResumeSendsTheRoot()
    {
        var service = new Recording();
        var page = Page(service);
        page.Update(Status(Root(1, "up_to_date")));
        var folder = page.Folders.Single();

        await page.PauseAsync(folder, PauseChoice.All.Single(choice => choice.Label == "Pause for 1 hour"));
        await page.PauseAsync(folder, PauseChoice.All.Single(choice => choice.Label == "Pause until I resume"));
        await page.ResumeAsync(folder);

        var pauses = service.Sent.Where(sent => sent.Operation == "pause").ToArray();
        Assert.All(pauses, sent => Assert.NotNull(sent.Key));
        Assert.Equal(1, pauses[0].Arguments!["root_id"]!.GetValue<int>());
        Assert.Equal(TimeZoneInfo.ConvertTime(Now, TimeZoneInfo.Local).AddHours(1).ToString("O", CultureInfo.InvariantCulture), pauses[0].Arguments!["until"]!.GetValue<string>());
        Assert.False(pauses[1].Arguments!.ContainsKey("until"));

        var resume = service.Sent.Single(sent => sent.Operation == "resume");
        Assert.Equal(1, resume.Arguments!["root_id"]!.GetValue<int>());
    }

    /// <summary>A removal confirmed by the person commits against the plan's digest, its question carrying what the plan says is still open and kept.</summary>
    [Fact]
    public async Task ARemovalConfirmedCommitsAgainstThePlansDigest()
    {
        var service = new Recording(Plans());
        var dialogs = new Dialogs(answer: true);
        var page = Page(service, dialogs);
        page.Update(Status(Root(1)));

        await page.RemoveAsync(page.Folders.Single());

        Assert.Equal(["plan_remove_root", "remove_root"], service.Sent.Select(sent => sent.Operation).ToArray());
        var commit = service.Sent[1];
        Assert.Equal(1, commit.Arguments!["root_id"]!.GetValue<int>());
        Assert.Equal("the plan's digest", commit.Arguments["plan_digest"]!.GetValue<string>());
        Assert.NotNull(commit.Key);
        var question = Assert.Single(dialogs.Shown);
        Assert.Equal(("Remove folder?", "Remove folder"), (question.Title, question.Confirm));
        Assert.Contains(question.Lines, line => line.Contains("1 conflict still needs a decision", StringComparison.Ordinal));
        Assert.Contains(question.Lines, line => line.Contains("2 kept copies stay in the folder", StringComparison.Ordinal));
    }

    /// <summary>A removal cancelled by the person stops after its plan and commits nothing.</summary>
    [Fact]
    public async Task ARemovalCancelledCommitsNothing()
    {
        var service = new Recording(Plans());
        var page = Page(service, new Dialogs(answer: false));
        page.Update(Status(Root(1)));

        await page.RemoveAsync(page.Folders.Single());

        Assert.Equal(["plan_remove_root"], service.Sent.Select(sent => sent.Operation).ToArray());
    }

    /// <summary>An addition by remote path plans with the path trimmed of slashes and spaces, then commits against the plan's digest and closes.</summary>
    [Fact]
    public async Task AnAdditionByRemotePathPlansTrimmedThenCommits()
    {
        var service = new Recording(Plans(shares: true));
        var page = Page(service, new Dialogs(answer: true));

        await page.BeginAddAsync("/home/user/Work");
        var adding = page.Adding;
        Assert.NotNull(adding);
        Assert.Equal(2, adding.Shares.Count);
        adding.RemotePath = " /Documents/Work/ ";
        await adding.ContinueCommand.ExecuteAsync(null);

        var plan = service.Sent.Single(sent => sent.Operation == "plan_add_root");
        Assert.NotNull(plan.Key);
        Assert.Equal("/home/user/Work", plan.Arguments!["path"]!.GetValue<string>());
        Assert.Equal("Documents/Work", plan.Arguments["remote_path"]!.GetValue<string>());

        var commit = service.Sent.Single(sent => sent.Operation == "add_root");
        Assert.NotNull(commit.Key);
        Assert.Equal("Documents/Work", commit.Arguments!["remote_path"]!.GetValue<string>());
        Assert.Equal("the plan's digest", commit.Arguments["plan_digest"]!.GetValue<string>());
        Assert.Null(page.Adding);
    }

    /// <summary>
    /// A plan that creates its remote folder says so in the question before anything is added, and a plan over a folder
    /// that exists does not.
    /// </summary>
    [Fact]
    public async Task AnAdditionIntoAFolderStillToBeCreatedSaysSo()
    {
        var answers = Plans();
        answers["plan_add_root"] = new("completed", new JsonObject
        {
            ["plan"] = new JsonObject { ["remote_create"] = new JsonObject { ["under"] = "my-files", ["names"] = new JsonArray("Notes") } },
            ["digest"] = "the plan's digest",
        }, null, null);
        var creating = new Dialogs(answer: true);
        var page = Page(new Recording(answers), creating);
        await page.BeginAddAsync("/mnt/archive/Notes");
        await page.Adding!.ContinueCommand.ExecuteAsync(null);

        var existing = new Dialogs(answer: true);
        var other = Page(new Recording(Plans()), existing);
        await other.BeginAddAsync("/home/user/Work");
        await other.Adding!.ContinueCommand.ExecuteAsync(null);

        Assert.Contains(Assert.Single(creating.Shown).Lines, line => line == "\"/mnt/archive/Notes\" will be synced with \"Notes\" in My files, which will be created when you add the folder.");
        Assert.Contains(Assert.Single(existing.Shown).Lines, line => line == "\"/home/user/Work\" will be synced with \"Work\" in My files.");
    }

    /// <summary>
    /// The confirmation says what a folder's backup leaves out and that Activity lists it, as the add-folder page does,
    /// never that the backup covers all of the folder's data.
    /// </summary>
    [Fact]
    public async Task TheConfirmationSaysWhatTheBackupLeavesOut()
    {
        var dialogs = new Dialogs(answer: false);
        var page = Page(new Recording(Plans()), dialogs);
        await page.BeginAddAsync("/home/user/Work");
        await page.Adding!.ContinueCommand.ExecuteAsync(null);

        var lines = Assert.Single(dialogs.Shown).Lines;
        Assert.Contains(lines, line => line.Contains("Symbolic links, devices, temporary files from other apps and excluded items are left out. See Activity for the list", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("all of its data", StringComparison.Ordinal));
    }

    /// <summary>An addition by share plans with the share's name and no remote path.</summary>
    [Fact]
    public async Task AnAdditionBySharePlansWithTheSharesName()
    {
        var service = new Recording(Plans(shares: true));
        var page = Page(service, new Dialogs(answer: true));

        await page.BeginAddAsync("/home/user/Work");
        var adding = page.Adding!;
        adding.UseShare = true;
        adding.Share = adding.Shares.Single(share => share.Usable);
        await adding.ContinueCommand.ExecuteAsync(null);

        var plan = service.Sent.Single(sent => sent.Operation == "plan_add_root");
        Assert.Equal("Team documents", plan.Arguments!["shared_name"]!.GetValue<string>());
        Assert.False(plan.Arguments.ContainsKey("remote_path"));
        var commit = service.Sent.Single(sent => sent.Operation == "add_root");
        Assert.Equal("Team documents", commit.Arguments!["shared_name"]!.GetValue<string>());
        Assert.Equal("the plan's digest", commit.Arguments["plan_digest"]!.GetValue<string>());
        Assert.Null(page.Adding);
    }

    /// <summary>A plan the service is still working out is followed under the key it was first asked with, and the folder is added once it is answered.</summary>
    [Fact]
    public async Task APlanStillWorkingIsFollowedByItsKey()
    {
        var service = new StillWorking(times: 2);
        var page = Following(service, new Dialogs(answer: true), TimeSpan.FromMinutes(1));
        await page.BeginAddAsync("/home/user/Work");
        page.Adding!.RemotePath = "Work";

        var adding = page.Adding.ContinueCommand.ExecuteAsync(null);

        Assert.Same(adding, await Task.WhenAny(adding, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)));
        await adding;
        Assert.Equal(3, service.PlanKeys.Count);
        Assert.NotNull(Assert.Single(service.PlanKeys.Distinct()));
        Assert.Null(page.Adding);
    }

    /// <summary>A plan that never settles is given up, and the person is told rather than left waiting.</summary>
    [Fact]
    public async Task APlanThatNeverSettlesIsGivenUp()
    {
        var dialogs = new Dialogs(answer: true);
        var page = Following(new StillWorking(times: int.MaxValue), dialogs, TimeSpan.FromMilliseconds(20));
        await page.BeginAddAsync("/home/user/Work");
        page.Adding!.RemotePath = "Work";

        var adding = page.Adding.ContinueCommand.ExecuteAsync(null);

        Assert.Same(adding, await Task.WhenAny(adding, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)));
        await adding;
        var told = Assert.Single(dialogs.Shown);
        Assert.Contains("taking longer than expected", told.Lines[0], StringComparison.Ordinal);
    }

    /// <summary>What the service refuses, or admits as failed, reaches the person with the service's own words.</summary>
    [Fact]
    public async Task ARefusalIsShownWithTheServicesOwnWords()
    {
        var refused = new Recording(new Dictionary<string, ServiceAnswer> { ["pause"] = new("refused", null, "unknown_root", "No root has that identity") });
        var asked = new Dialogs(answer: true);
        var page = Page(refused, asked);
        page.Update(Status(Root(1, "paused")));

        await page.PauseAsync(page.Folders.Single(), PauseChoice.All[0]);

        var question = Assert.Single(asked.Shown);
        Assert.Equal("Couldn't pause sync", question.Title);
        Assert.Contains(question.Lines, line => line.Contains("No root has that identity", StringComparison.Ordinal));

        var failed = new Recording(new Dictionary<string, ServiceAnswer> { ["pause"] = new("failed", new JsonObject { ["state"] = "failed", ["result"] = "failed: the folder could not be paused" }, null, null) });
        var told = new Dialogs(answer: true);
        var failing = Page(failed, told);
        failing.Update(Status(Root(1, "up_to_date")));

        await failing.PauseAsync(failing.Folders.Single(), PauseChoice.All[0]);

        var failure = Assert.Single(told.Shown);
        Assert.Contains(failure.Lines, line => line.Contains("failed: the folder could not be paused", StringComparison.Ordinal));
    }

    private static MyComputerViewModel Page(Recording? service = null, Dialogs? dialogs = null) =>
        new(service ?? new Recording(), dialogs ?? new Dialogs(answer: true), new RecordingDesktop(), new FixedTime(Now), Zone);

    /// <summary>The answers the service gives to a plan and a shares read; every other operation is accepted.</summary>
    private static Dictionary<string, ServiceAnswer> Plans(bool shares = false)
    {
        var answers = new Dictionary<string, ServiceAnswer>
        {
            ["plan_remove_root"] = new("completed", new JsonObject
            {
                ["plan"] = new JsonObject
                {
                    ["open_conflicts"] = new JsonArray(new JsonObject { ["path"] = "both.txt" }),
                    ["recovery_entries"] = new JsonArray(new JsonObject { ["path"] = "kept/one" }, new JsonObject { ["path"] = "kept/two" }),
                },
                ["digest"] = "the plan's digest",
            }, null, null),
            ["plan_add_root"] = new("completed", new JsonObject { ["plan"] = new JsonObject(), ["digest"] = "the plan's digest" }, null, null),
        };
        if (shares)
        {
            answers["shares"] = new("completed", new JsonArray(
                new JsonObject { ["name"] = "Team documents", ["usable"] = true },
                new JsonObject { ["name"] = "Old share", ["usable"] = false, ["reason"] = "it is in Trash" }), null, null);
        }

        return answers;
    }

    private static JsonArray Status(params JsonObject[] roots) => [.. roots];

    private static JsonObject Root(int id, string state = "up_to_date") => new() { ["root_id"] = id, ["path"] = $"/roots/{id}", ["state"] = state, ["failures"] = new JsonArray() };

    private sealed record Sent(string Operation, JsonObject? Arguments, string? Key);

    /// <summary>Answers a plan as still working the given number of times and then with the plan, and accepts everything else; the page sees it through the follower the app wraps every request in.</summary>
    private sealed class StillWorking(int times) : IServiceClient
    {
        public List<string?> PlanKeys { get; } = [];

        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            if (operation != "plan_add_root")
            {
                return Task.FromResult<ServiceAnswer?>(new ServiceAnswer("accepted", new JsonObject(), null, null));
            }

            PlanKeys.Add(idempotencyKey);
            return Task.FromResult<ServiceAnswer?>(PlanKeys.Count <= times
                ? new ServiceAnswer("accepted", new JsonObject { ["state"] = "working", ["idempotency_key"] = idempotencyKey }, null, null)
                : new ServiceAnswer("completed", new JsonObject { ["plan"] = new JsonObject(), ["digest"] = "the plan's digest" }, null, null));
        }
    }

    private static MyComputerViewModel Following(IServiceClient service, IDialogs dialogs, TimeSpan followedFor) =>
        new(new FollowedAnswers(service, new FixedTime(Now), (_, _) => { }), dialogs, new RecordingDesktop(), new FixedTime(Now), Zone) { PlanFollowedFor = followedFor };

    /// <summary>Records every request the page sends and answers from a map, accepting whatever the map does not hold.</summary>
    private sealed class Recording(Dictionary<string, ServiceAnswer>? answers = null) : IServiceClient
    {
        public List<Sent> Sent { get; } = [];

        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            Sent.Add(new(operation, arguments?.DeepClone() as JsonObject, idempotencyKey));
            return Task.FromResult<ServiceAnswer?>(answers is not null && answers.TryGetValue(operation, out var answer)
                ? answer
                : new ServiceAnswer("accepted", new JsonObject(), null, null));
        }
    }

    /// <summary>Answers every question as told, recording what was asked.</summary>
    private sealed class Dialogs(bool answer) : IDialogs
    {
        public List<(string Title, IReadOnlyList<string> Lines, string? Confirm)> Shown { get; } = [];

        public Task<bool> ConfirmAsync(string title, IReadOnlyList<string> lines, string confirm)
        {
            Shown.Add((title, lines, confirm));
            return Task.FromResult(answer);
        }

        public Task InformAsync(string title, IReadOnlyList<string> lines)
        {
            Shown.Add((title, lines, null));
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTime(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
