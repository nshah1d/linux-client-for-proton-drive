using System.Globalization;
using System.Text.Json.Nodes;
using DriveLinux.App.Service;
using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// Activity over a recording stand-in service: every read mapped into the page, every operation sent with its exact
/// arguments and a key, the confirmations answered both ways, refusals reaching the person, the sidebar's badge and the
/// corrected fold of an unreachable remote.
/// </summary>
public sealed class ActivityTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The roots a page over two folders reaches with every pause and resume.</summary>
    private static readonly int[] RootIds = [1, 2];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Every read is mapped: the items under way first with their direction, size and elapsed time, the failures apart under a heading that counts them, the conflicts with both versions, and the recovery area.</summary>
    [Fact]
    public async Task EveryReadIsMappedIntoThePage()
    {
        var page = Page();

        await page.UpdateAsync(Status(Root(1, "up_to_date", failures: 1)), Cancel);

        var uploading = page.Items[0];
        var downloaded = page.Items[1];
        Assert.Equal(2, page.Items.Count);
        Assert.Equal((true, "Icon.Fluent.ArrowUp", "45%", "Icon.Status.Synchronizing"), (uploading.Up, uploading.DirectionIconKey, uploading.WhereText, uploading.IconKey));
        Assert.Equal("Uploading to Proton Drive", uploading.TypeText);
        Assert.Equal((false, "Icon.Fluent.ArrowDown", "30 minutes ago", "Icon.Status.Synchronized"), (downloaded.Up, downloaded.DirectionIconKey, downloaded.WhereText, downloaded.IconKey));
        Assert.Equal("Downloaded from Proton Drive", downloaded.TypeText);
        Assert.Equal(("Documents", "4 KB"), (downloaded.Folder, downloaded.SizeText));

        var issue = Assert.Single(page.Issues);
        Assert.Equal(("docs/stuck.txt", "The folder cannot be written"), (issue.Path, issue.Text));
        Assert.Equal(("Sync issues (1)", 2), (page.IssuesHeading, page.Attention));

        var conflict = Assert.Single(page.Conflicts);
        Assert.Equal(("notes.txt", ".ProtonDriveLinux/Recovery/entry-1/notes (kept copy)", true, true, true, true),
            (conflict.OriginalPath, conflict.KeptPath, conflict.OffersRestore, conflict.OffersKeepBoth, conflict.OffersExport, conflict.OffersDiscard));
        Assert.Contains("sha1-local", conflict.Digests, StringComparison.Ordinal);
        Assert.Contains("sha1-remote", conflict.Digests, StringComparison.Ordinal);
        Assert.Equal("Conflicts (1)", page.ConflictsHeading);

        var kept = Assert.Single(page.Recovery);
        Assert.Equal(("old.txt", "1 KB"), (kept.OriginalPath, kept.SizeText));
        Assert.Equal("Kept copies (1)", page.RecoveryHeading);
        Assert.Single(page.Retries);
        Assert.True(page.HasContent);
        Assert.Equal("Some items couldn't sync", page.StatusText);
    }

    /// <summary>An item under way or done reads as such on each replica.</summary>
    [Fact]
    public void AnItemUnderWayOrDoneReadsAsSuch()
    {
        Assert.Equal("Uploading to Proton Drive", ViewModels.ActivityViewModel.TypeText("Remote", "Upload", "InProgress"));
        Assert.Equal("Moved to Proton Drive Trash", ViewModels.ActivityViewModel.TypeText("Remote", "Delete", "Succeeded"));
        Assert.Equal("Deleted", ViewModels.ActivityViewModel.TypeText("Local", "Delete", "Succeeded"));
        Assert.Equal("Updates checked", ViewModels.ActivityViewModel.TypeText("Local", "FetchUpdates", "Succeeded"));
    }

    /// <summary>An item that failed, stopped on a file in use, was skipped or was cancelled never reads as done.</summary>
    [Fact]
    public void AnItemThatDidNotSucceedNeverReadsAsDone()
    {
        Assert.Equal("Upload failed", ViewModels.ActivityViewModel.TypeText("Remote", "Upload", "Failed"));
        Assert.Equal("Upload stopped: the file was in use", ViewModels.ActivityViewModel.TypeText("Remote", "Upload", "Warning"));
        Assert.Equal("Download skipped", ViewModels.ActivityViewModel.TypeText("Local", "Download", "Skipped"));
        Assert.Equal("Delete cancelled", ViewModels.ActivityViewModel.TypeText("Remote", "Delete", "Cancelled"));
    }

    /// <summary>
    /// An empty page says the files are up to date only while the status does: a folder still settling, with its reason
    /// above, says nothing is transferring instead.
    /// </summary>
    [Fact]
    public async Task AFolderStillSettlingNeverReadsUpToDate()
    {
        var page = Page(Empty());

        await page.UpdateAsync(Status(Root(1, "pending", "The pass used all 40 engine passes it is given before the root settled")), Cancel);
        Assert.Equal((false, true, "Syncing"), (page.ShowIdle, page.ShowQuiet, page.StatusText));
        Assert.StartsWith("The pass used all 40 engine passes", page.StatusReason, StringComparison.Ordinal);

        await page.UpdateAsync(Status(Root(1, "up_to_date")), Cancel);
        Assert.Equal((true, false, "Up to date"), (page.ShowIdle, page.ShowQuiet, page.StatusText));
    }

    /// <summary>The placeholders: the service not answering, every folder paused, and nothing to show while it runs.</summary>
    [Fact]
    public async Task ThePlaceholdersFollowTheServiceAndThePause()
    {
        var page = Page(Empty());

        await page.UpdateAsync(null, Cancel);
        Assert.True(page.ShowStopped);
        Assert.False(page.ShowPauseButton);
        Assert.Equal("Sync service isn't responding", page.StatusText);

        await page.UpdateAsync(Status(Root(1, "up_to_date")), Cancel);
        Assert.True(page.ShowIdle);
        Assert.Equal("Up to date", page.StatusText);
        Assert.True(page.ShowPauseButton);

        await page.UpdateAsync(Status(
            Root(1, "paused", reason: "Paused until 2026-10-22T07:00:00Z"),
            Root(2, "paused", reason: "Paused until 2026-10-23T07:00:00Z")), Cancel);
        Assert.True(page.ShowPaused);
        Assert.True(page.EveryRootPaused);
        Assert.False(page.ShowPauseButton);
        Assert.Equal(
            $"(until {TimeZoneInfo.ConvertTime(new DateTimeOffset(2026, 10, 22, 7, 0, 0, TimeSpan.Zero), TimeZoneInfo.Local).ToString("d MMM HH:mm", CultureInfo.InvariantCulture)})",
            page.PausedUntil);
    }

    /// <summary>A pause reaches every folder with its end under a key, an indefinite pause sends no end, and a resume reaches every folder.</summary>
    [Fact]
    public async Task PauseAndResumeReachEveryRoot()
    {
        var service = new Recording();
        var page = Page(service);
        await page.UpdateAsync(Status(Root(1, "up_to_date"), Root(2, "up_to_date")), Cancel);

        await page.PauseAsync(PauseChoice.All[0]);
        await page.PauseAsync(PauseChoice.All[4]);
        await page.ResumeCommand.ExecuteAsync(null);

        var pauses = service.Sent.Where(sent => sent.Operation == "pause").ToList();
        Assert.Equal(4, pauses.Count);
        Assert.All(pauses, sent => Assert.NotNull(sent.Key));
        Assert.All(pauses, sent => Assert.Contains(sent.Arguments!["root_id"]!.GetValue<int>(), RootIds));
        Assert.Equal(
            TimeZoneInfo.ConvertTime(Now, TimeZoneInfo.Local).AddHours(1).ToString("O", CultureInfo.InvariantCulture),
            pauses[0].Arguments!["until"]!.GetValue<string>());
        Assert.All(pauses.Skip(2), sent => Assert.False(sent.Arguments!.ContainsKey("until")));

        var resumes = service.Sent.Where(sent => sent.Operation == "resume").ToList();
        Assert.Equal(2, resumes.Count);
        Assert.All(resumes, sent => Assert.Single(sent.Arguments!));
    }

    /// <summary>Reading a folder again from Proton is confirmed first: confirmed it sends the root with a key, cancelled it sends nothing.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task ReadAgainIsConfirmedFirst(bool confirmed, int sends)
    {
        var service = new Recording();
        var page = Page(service, new Dialogs(confirmed));
        await page.UpdateAsync(Status(Root(1, "up_to_date", failures: 1)), Cancel);

        await page.Retries.Single().Command.ExecuteAsync(null);

        var read = service.Sent.Where(sent => sent.Operation == "reconcile").ToList();
        Assert.Equal(sends, read.Count);
        if (sends == 1)
        {
            Assert.Equal(1, read[0].Arguments!["root_id"]!.GetValue<int>());
            Assert.NotNull(read[0].Key);
        }
    }

    /// <summary>A conflict is resolved with the choice the service accepts, its kept bytes are exported to the chosen place, and discarding them is confirmed first.</summary>
    [Fact]
    public async Task AConflictIsResolvedAndItsKeptBytesActedOn()
    {
        var service = new Recording();
        var asked = new Dialogs(answer: true);
        var page = Page(service, asked);
        await page.UpdateAsync(Status(Root(1, "up_to_date")), Cancel);
        var conflict = page.Conflicts.Single();

        conflict.RestoreCommand.Execute(null);
        conflict.KeepBothCommand.Execute(null);
        await page.ExportAsync(conflict, "/tmp/out");
        await page.DiscardAsync(conflict);

        var acted = service.Sent
            .Where(sent => sent.Operation is "resolve_conflict" or "export_recovery" or "discard_recovery")
            .ToList();
        Assert.Equal(
            [
                ("resolve_conflict", "restore"),
                ("resolve_conflict", "keep_both"),
                ("export_recovery", "entry-1"),
                ("discard_recovery", "entry-1"),
            ],
            acted.Select(sent => (sent.Operation, sent.Arguments!["action"]?.GetValue<string>() ?? sent.Arguments["entry_id"]!.GetValue<string>())).ToArray());
        Assert.All(acted.Take(2), sent =>
        {
            Assert.Equal(7L, sent.Arguments!["conflict_id"]!.GetValue<long>());
            Assert.NotNull(sent.Key);
        });
        Assert.Equal("/tmp/out", acted[2].Arguments!["destination"]!.GetValue<string>());
        Assert.Equal("notes.txt", acted[3].Arguments!["original_path"]!.GetValue<string>());
        Assert.Single(asked.Shown);

        var cancelled = new Recording();
        var second = Page(cancelled, new Dialogs(answer: false));
        await second.UpdateAsync(Status(Root(1, "up_to_date")), Cancel);
        await second.DiscardAsync(second.Conflicts.Single());
        Assert.Equal(["activity", "conflicts", "recovery"], cancelled.Sent.Select(sent => sent.Operation).ToArray());
    }

    /// <summary>Two roots can each hold an entry of the same identifier, so a row's command acts on the row's own root.</summary>
    [Fact]
    public async Task ARecoveryRowsCommandActsOnItsOwnRootWhenAnotherHoldsTheSameEntry()
    {
        var service = new Recording();
        var page = Page(service, new Dialogs(answer: true));
        await page.UpdateAsync(Status(Root(1, "up_to_date"), Root(2, "up_to_date")), Cancel);
        var second = page.Recovery.Single(entry => entry.RootId == 2);

        await second.DiscardCommand.ExecuteAsync(null);

        Assert.Equal(2, service.Sent.Single(sent => sent.Operation == "discard_recovery").Arguments!["root_id"]!.GetValue<int>());
    }

    /// <summary>A refresh empties the page's lists while it reads, so a row's command acts on the row and never looks itself up.</summary>
    [Fact]
    public async Task ARowsCommandActsWhileARefreshHasEmptiedTheLists()
    {
        var service = new Recording();
        var page = Page(service, new Dialogs(answer: true));
        await page.UpdateAsync(Status(Root(1, "up_to_date")), Cancel);
        var conflict = page.Conflicts.Single();
        var entry = page.Recovery.Single();
        page.Conflicts.Clear();
        page.Recovery.Clear();

        await conflict.RestoreCommand.ExecuteAsync(null);
        await conflict.KeepBothCommand.ExecuteAsync(null);
        await entry.DiscardCommand.ExecuteAsync(null);

        Assert.Equal(2, service.Sent.Count(sent => sent.Operation == "resolve_conflict"));
        Assert.Single(service.Sent, sent => sent.Operation == "discard_recovery");
    }

    /// <summary>A recovery entry is exported to the chosen place, and discarded only once the person confirms it.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task ARecoveryEntryIsDiscardedOnlyWhenConfirmed(bool confirmed, int sends)
    {
        var service = new Recording();
        var page = Page(service, new Dialogs(confirmed));
        await page.UpdateAsync(Status(Root(1, "up_to_date")), Cancel);

        await page.ExportAsync(page.Recovery.Single(), "/tmp/out");
        await page.DiscardAsync(page.Recovery.Single());

        var exported = service.Sent.Single(sent => sent.Operation == "export_recovery");
        Assert.Equal(("entry-1", "/tmp/out", 1), (exported.Arguments!["entry_id"]!.GetValue<string>(), exported.Arguments["destination"]!.GetValue<string>(), exported.Arguments["root_id"]!.GetValue<int>()));
        Assert.Equal(sends, service.Sent.Count(sent => sent.Operation == "discard_recovery"));
        if (sends == 1)
        {
            var discarded = service.Sent.Single(sent => sent.Operation == "discard_recovery");
            Assert.Equal(("entry-1", "old.txt"), (discarded.Arguments!["entry_id"]!.GetValue<string>(), discarded.Arguments["original_path"]!.GetValue<string>()));
            Assert.NotNull(discarded.Key);
        }
    }

    /// <summary>What the service refuses reaches the person with the service's own words.</summary>
    [Fact]
    public async Task ARefusalIsShownWithTheServicesOwnWords()
    {
        var asked = new Dialogs(answer: true);
        var page = Page(new Recording { Refusals = ["pause"] }, asked);
        await page.UpdateAsync(Status(Root(1, "up_to_date")), Cancel);

        await page.PauseAsync(PauseChoice.All[0]);

        var shown = Assert.Single(asked.Shown);
        Assert.Equal("Couldn't pause sync", shown.Title);
        Assert.Contains(shown.Lines, line => line.Contains("The folder cannot be paused", StringComparison.Ordinal));
    }

    /// <summary>An unreachable remote reads as a failure, never as the app's offline status.</summary>
    [Fact]
    public async Task AnUnreachableRemoteIsAnErrorNamingItsRoot()
    {
        var page = Page(Empty());

        await page.UpdateAsync(Status(Root(1, "remote_unreachable", reason: "The remote folder is gone")), Cancel);

        Assert.Equal(("Sync failed", "Icon.Status.Error", "Brush.Negative"), (page.StatusText, page.StatusIconKey, page.StatusBrushKey));
    }

    /// <summary>A link to Proton that failed reads as offline in the status line, never as a failure, with the reason beneath it.</summary>
    [Fact]
    public async Task ALinkThatFailedReadsAsOffline()
    {
        var page = Page(Empty());
        var unreached = Root(1, "pending", reason: "Couldn't reach Proton Drive. Nothing was synced. Sync will try again: no route to host");
        unreached["offline"] = true;

        await page.UpdateAsync(Status(unreached), Cancel);

        Assert.Equal(("Offline", "Icon.Status.Offline", "Brush.Warning"), (page.StatusText, page.StatusIconKey, page.StatusBrushKey));
        Assert.StartsWith("Couldn't reach Proton Drive", page.StatusReason, StringComparison.Ordinal);
    }

    /// <summary>The sidebar's Activity entry counts the failures and the open conflicts.</summary>
    [Fact]
    public async Task TheSidebarBadgeCountsFailuresAndConflicts()
    {
        var model = new MainViewModel(new Recording());

        await model.RefreshAsync(Cancel);

        Assert.Equal(2, model.Navigation.Single(item => item.Page == AppPage.Activity).Badge);
    }

    /// <summary>
    /// The items a folder does not synchronise are listed apart, each with its folder and why, and count as content
    /// without counting as attention, since none is a failure.
    /// </summary>
    [Fact]
    public async Task ItemsNotSynchronisedAreListedWithWhy()
    {
        var page = Page(Empty());
        var root = Root(1, "up_to_date");
        root["coverage"] = new JsonArray(
            new JsonObject { ["relative_path"] = "build", ["kind"] = "excluded" },
            new JsonObject { ["relative_path"] = "photos/link", ["kind"] = "unsupported_object" },
            new JsonObject { ["relative_path"] = "odd", ["kind"] = "a_kind_not_yet_named" });

        await page.UpdateAsync(Status(root), Cancel);

        Assert.Equal(
            [("build", "Documents", "Excluded by this folder's rules"), ("photos/link", "Documents", "Symbolic links, devices, sockets and pipes can't sync"), ("odd", "Documents", "a_kind_not_yet_named")],
            page.Coverage.Select(row => (row.Path, row.Folder, row.Text)).ToArray());
        Assert.Equal(("Not synced (3)", true, true, 0), (page.CoverageHeading, page.HasCoverage, page.HasContent, page.Attention));
        Assert.False(page.ShowIdle);
        Assert.Equal("Up to date", page.StatusText);
    }

    /// <summary>
    /// Many items not synchronised for the same reason make one counted group, so a folder holding hundreds of links shows
    /// one line for them; every item stays in its group under its folder's name.
    /// </summary>
    [Fact]
    public async Task ItemsNotSynchronisedAreGroupedByReasonWithACount()
    {
        var page = Page(Empty());
        var root = Root(1, "up_to_date");
        var gaps = new JsonArray();
        for (var index = 0; index < 150; index++)
        {
            gaps.Add(new JsonObject { ["relative_path"] = $"vendor/headers/h{index}.h", ["kind"] = "unsupported_object" });
        }

        gaps.Add(new JsonObject { ["relative_path"] = "build", ["kind"] = "excluded" });
        gaps.Add(new JsonObject { ["relative_path"] = "docs/.~lock.report.odt#", ["kind"] = "temporary_name" });
        root["coverage"] = gaps;

        await page.UpdateAsync(Status(root), Cancel);

        Assert.Equal(
            ["Symbolic links, devices, sockets and pipes can't sync (150)", "Excluded by this folder's rules (1)", "Temporary files from other apps (1)"],
            page.CoverageGroups.Select(group => group.Heading).ToArray());
        Assert.Equal("Documents/vendor/headers/h0.h", page.CoverageGroups[0].Rows[0].Shown);
        Assert.Equal("Not synced (152)", page.CoverageHeading);
    }

    /// <summary>
    /// Each row names the item and where it is apart, so a long path keeps its name; a failure the service reports by its
    /// code alone is told in words; and each kind of conflict says what happened.
    /// </summary>
    [Fact]
    public async Task RowsNameTheItemApartAndSayWhatHappened()
    {
        var page = Page();
        var root = Root(1, "pending");
        root["failures"] = new JsonArray(new JsonObject { ["path"] = "work/plans/Project_Plan.md", ["side"] = "Remote", ["code"] = "identity_mismatch" });

        await page.UpdateAsync(Status(root), Cancel);

        var issue = Assert.Single(page.Issues);
        Assert.Equal(("Project_Plan.md", "Documents/work/plans"), (issue.Name, issue.Where));
        Assert.Equal("Changed during sync. It will sync again once the changes settle", issue.Text);
        Assert.Equal("Couldn't sync this item (a code not yet named)", IssueRow.Why("a_code_not_yet_named"));

        var conflict = Assert.Single(page.Conflicts);
        Assert.Equal(("notes.txt", "Documents"), (conflict.Name, conflict.Where));
        var kept = Assert.Single(page.Recovery);
        Assert.Equal(("old.txt", "Documents · 1 KB · kept 20 Oct 10:30"), (kept.Name, kept.DetailText));
    }

    private static ActivityViewModel Page(Recording? service = null, Dialogs? dialogs = null) =>
        new(service ?? new Recording(), dialogs ?? new Dialogs(answer: true), new FixedTime(Now), TimeZoneInfo.Local);

    /// <summary>A service that answers every read with nothing, so a page over it holds only what status gives it.</summary>
    private static Recording Empty() => new(new Dictionary<string, JsonNode?>
    {
        ["activity"] = new JsonArray(),
        ["conflicts"] = new JsonArray(),
        ["recovery"] = new JsonArray(),
    });

    private static JsonArray Status(params JsonObject[] roots) => [.. roots];

    private static JsonObject Root(int id, string state, string? reason = null, int failures = 0) => new()
    {
        ["root_id"] = id,
        ["path"] = "/home/user/Documents",
        ["state"] = state,
        ["reason"] = reason,
        ["failures"] = new JsonArray(Enumerable.Range(0, failures).Select(_ => (JsonNode?)new JsonObject
        {
            ["path"] = "docs/stuck.txt",
            ["side"] = "Local",
            ["code"] = "IO",
            ["message"] = "The folder cannot be written",
        }).ToArray()),
    };

    /// <summary>
    /// The service's answers the page reads, recording every request it sends: one root with work under way, work
    /// finished, a failure, a conflict and a kept copy. Every operation it does not refuse is accepted.
    /// </summary>
    private sealed class Recording(Dictionary<string, JsonNode?>? reads = null) : IServiceClient
    {
        public List<(string Operation, JsonObject? Arguments, string? Key)> Sent { get; } = [];

        /// <summary>Operations answered as a refusal with this message.</summary>
        public IReadOnlyList<string> Refusals { get; init; } = [];

        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            Sent.Add((operation, arguments?.DeepClone() as JsonObject, idempotencyKey));
            if (Refusals.Contains(operation))
            {
                return Task.FromResult<ServiceAnswer?>(new ServiceAnswer("refused", null, "unknown_root", "The folder cannot be paused"));
            }

            if (reads is not null && reads.TryGetValue(operation, out var read))
            {
                return Task.FromResult<ServiceAnswer?>(new ServiceAnswer("completed", read?.DeepClone(), null, null));
            }

            return Task.FromResult<ServiceAnswer?>(IsRead(operation)
                ? new ServiceAnswer("completed", Read(operation), null, null)
                : new ServiceAnswer("accepted", new JsonObject(), null, null));
        }

        private static bool IsRead(string operation) => operation is "status" or "account" or "activity" or "conflicts" or "recovery";

        private static JsonNode Read(string operation) => operation switch
        {
            "status" => Status(Root(1, "up_to_date", failures: 1)),
            "account" => new JsonObject { ["address"] = "person@example.invalid", ["used_bytes"] = 1L, ["max_bytes"] = 2L },
            "activity" => new JsonArray(new JsonObject
            {
                ["root_id"] = 1,
                ["in_progress"] = new JsonArray(new JsonObject
                {
                    ["path"] = "docs/report.docx",
                    ["side"] = "Remote",
                    ["kind"] = "Upload",
                    ["status"] = "InProgress",
                    ["size"] = 2048L,
                    ["progress"] = 0.45,
                    ["at"] = "2026-10-21T11:59:00Z",
                }),
                ["recent"] = new JsonArray(new JsonObject
                {
                    ["path"] = "photos/holiday.jpg",
                    ["side"] = "Local",
                    ["kind"] = "Download",
                    ["status"] = "Succeeded",
                    ["size"] = 4096L,
                    ["progress"] = 1.0,
                    ["at"] = "2026-10-21T11:30:00Z",
                }),
            }),
            "conflicts" => new JsonArray(new JsonObject
            {
                ["id"] = 7L,
                ["root_id"] = 1,
                ["kind"] = "edit_conflict",
                ["original_path"] = "notes.txt",
                ["recovery_path"] = ".ProtonDriveLinux/Recovery/entry-1/notes (kept copy)",
                ["recorded_at"] = "2026-10-21T10:00:00Z",
                ["local_sha1"] = "sha1-local",
                ["remote_sha1"] = "sha1-remote",
                ["actions"] = new JsonArray("resolve_conflict:restore", "resolve_conflict:keep_both", "export_recovery", "discard_recovery"),
            }),
            "recovery" => new JsonArray(new JsonObject
            {
                ["id"] = "entry-1",
                ["object_path"] = ".ProtonDriveLinux/Recovery/entry-1/old.txt",
                ["manifest"] = new JsonObject
                {
                    ["original_path"] = "old.txt",
                    ["identity"] = 5L,
                    ["is_directory"] = false,
                    ["size"] = 1024L,
                    ["last_write_time_utc"] = "2026-10-20T10:00:00Z",
                    ["recovered_at_utc"] = "2026-10-20T10:30:00Z",
                    ["reason"] = "engine_deletion",
                },
            }),
            _ => new JsonObject(),
        };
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
