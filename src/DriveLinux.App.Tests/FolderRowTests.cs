using System.Text.Json.Nodes;
using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// One folder row as My computer shows it: each root state's line, drawing and colour, failures counted in the client's
/// wording, and a pause's end read in the desktop's own time zone.
/// </summary>
public sealed class FolderRowTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test zone", TimeSpan.FromHours(2), "Test zone", "Test zone");

    /// <summary>Each root state the socket names gives its own line, drawing and colour.</summary>
    [Theory]
    [InlineData("up_to_date", "Up to date", "Icon.Status.Synchronized", "Brush.Positive")]
    [InlineData("pending", "Syncing", "Icon.Status.Synchronizing", "Brush.Primary")]
    [InlineData("signed_out", "Signed out", "Icon.Status.Error", "Brush.Negative")]
    [InlineData("remote_unreachable", "Proton Drive folder unavailable", "Icon.Status.Warning", "Brush.Warning")]
    [InlineData("changes_refused", "Proton Drive refused changes", "Icon.Status.Warning", "Brush.Warning")]
    [InlineData("beyond_supported_size", "Too many files to sync", "Icon.Status.Warning", "Brush.Warning")]
    [InlineData("source_unavailable", "Synced folder missing", "Icon.Status.Error", "Brush.Negative")]
    [InlineData("storage_changed", "Synced folder changed", "Icon.Status.Error", "Brush.Negative")]
    [InlineData("storage_ambiguous", "Can't identify the sync drive", "Icon.Status.Error", "Brush.Negative")]
    [InlineData("unreadable", "Can't access the synced folder", "Icon.Status.Error", "Brush.Negative")]
    [InlineData("unwatchable", "Can't watch all folders", "Icon.Status.Error", "Brush.Negative")]
    [InlineData("failed", "Sync failed", "Icon.Status.Error", "Brush.Negative")]
    public void EachStateGivesItsLineDrawingAndColour(string state, string text, string icon, string brush)
    {
        var folder = new FolderViewModel(1, new NoActions());

        folder.Update(Root(state), Zone);

        Assert.Equal((text, icon, brush), (folder.StateText, folder.IconKey, folder.BrushKey));
    }

    /// <summary>A folder up to date with failures listed is a warning counting them, one or many, and a folder still working carries the count as its detail.</summary>
    [Theory]
    [InlineData(1, "1 item couldn't sync")]
    [InlineData(3, "3 items couldn't sync")]
    public void FailuresAreCounted(int count, string line)
    {
        var folder = new FolderViewModel(1, new NoActions());
        var root = Root("up_to_date");
        root["failures"] = new JsonArray(Enumerable.Range(0, count).Select(_ => (JsonNode?)new JsonObject { ["path"] = "a.txt" }).ToArray());
        var working = new FolderViewModel(1, new NoActions());
        var pending = Root("pending");
        pending["failures"] = new JsonArray(new JsonObject { ["path"] = "a.txt" }, new JsonObject { ["path"] = "b.txt" });

        folder.Update(root, Zone);
        working.Update(pending, Zone);

        Assert.Equal((line, "Icon.Status.Warning", "Brush.Warning"), (folder.StateText, folder.IconKey, folder.BrushKey));
        Assert.Equal(("Syncing", "2 items couldn't sync"), (working.StateText, working.Detail));
    }

    /// <summary>A paused folder with an end time reads it in the given zone; an indefinite pause or a reason that names no time reads Paused alone.</summary>
    [Fact]
    public void APausedFolderReadsItsEndTimeInTheGivenZone()
    {
        var folder = new FolderViewModel(1, new NoActions());
        var until = Root("paused");
        until["reason"] = "Paused until 2026-10-22T07:00:00Z";

        folder.Update(until, Zone);

        Assert.Equal("Paused (until 22 Oct 09:00)", folder.StateText);
        Assert.True(folder.IsPaused);

        foreach (var reason in new string?[] { null, "Paused until later on" })
        {
            var indefinite = new FolderViewModel(1, new NoActions());
            var paused = Root("paused");
            paused["reason"] = reason;
            indefinite.Update(paused, Zone);
            Assert.Equal("Paused", indefinite.StateText);
        }
    }

    /// <summary>A state that needs the service's own account carries it as the row's detail; the synced and paused states fold theirs away.</summary>
    [Fact]
    public void TheServicesReasonBecomesTheRowsDetail()
    {
        var folder = new FolderViewModel(1, new NoActions());
        var root = Root("source_unavailable");
        root["reason"] = "the service's own account";

        folder.Update(root, Zone);

        Assert.Equal("the service's own account", folder.Detail);
    }

    /// <summary>
    /// A folder still working says why it waits, in the service's own words, when nothing is failing; a folder up to date
    /// with items it does not synchronise says how many and where they are listed.
    /// </summary>
    [Fact]
    public void AFolderSaysWhyItWaitsAndHowManyItemsItLeavesOut()
    {
        var waiting = new FolderViewModel(1, new NoActions());
        var pending = Root("pending");
        pending["reason"] = "Proton's certificate was refused; the pass ends and runs again";
        var leaving = new FolderViewModel(1, new NoActions());
        var covered = Root("up_to_date");
        covered["coverage"] = new JsonArray(
            new JsonObject { ["relative_path"] = "build", ["kind"] = "excluded" },
            new JsonObject { ["relative_path"] = "link", ["kind"] = "unsupported_object" });
        var one = new FolderViewModel(1, new NoActions());
        var single = Root("up_to_date");
        single["coverage"] = new JsonArray(new JsonObject { ["relative_path"] = "~$draft.docx", ["kind"] = "temporary_name" });

        waiting.Update(pending, Zone);
        leaving.Update(covered, Zone);
        one.Update(single, Zone);

        Assert.Equal(("Syncing", pending["reason"]!.GetValue<string>()), (waiting.StateText, waiting.Detail));
        Assert.Equal(("Up to date", "2 items aren't synced. See Activity"), (leaving.StateText, leaving.Detail));
        Assert.Equal("1 item isn't synced. See Activity", one.Detail);
    }

    /// <summary>A folder whose latest pass found Proton out of reach reads as offline, with the service's reason as its detail.</summary>
    [Fact]
    public void AFolderThatFoundProtonOutOfReachReadsAsOffline()
    {
        var folder = new FolderViewModel(1, new NoActions());
        var unreached = Root("pending");
        unreached["offline"] = true;
        unreached["reason"] = "Couldn't reach Proton Drive. Nothing was synced. Sync will try again: no route to host";

        folder.Update(unreached, Zone);

        Assert.Equal(("Offline", "Icon.Status.Offline", "Brush.Warning"), (folder.StateText, folder.IconKey, folder.BrushKey));
        Assert.Equal(unreached["reason"]!.GetValue<string>(), folder.Detail);
    }

    private static JsonObject Root(string state) => new() { ["root_id"] = 1, ["path"] = "/home/user/Documents", ["state"] = state, ["failures"] = new JsonArray() };

    private sealed class NoActions : IFolderActions
    {
        public void Open(FolderViewModel folder)
        {
        }

        public Task PauseAsync(FolderViewModel folder, PauseChoice choice) => Task.CompletedTask;

        public Task ResumeAsync(FolderViewModel folder) => Task.CompletedTask;

        public Task RemoveAsync(FolderViewModel folder) => Task.CompletedTask;
    }
}
