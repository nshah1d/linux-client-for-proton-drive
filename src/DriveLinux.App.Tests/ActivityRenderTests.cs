using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using DriveLinux.App.Service;
using DriveLinux.App.ViewModels;
using DriveLinux.App.Views;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// Activity drawn as a person sees it, in each appearance and in each of its states: busy with work under way, a
/// failure and a conflict, empty, paused, the service not answering, a discard's confirmation, a folder that leaves
/// items out, a crowded whole drive, a drive still settling, new files held while they are written, and an answer the
/// app cannot read. A frame must show
/// the page, its status and any dialog; where PDL_SHOTS names a directory, each frame is saved there for the visual
/// pass.
/// </summary>
public sealed class ActivityRenderTests
{
    public static TheoryData<string, string> Cases => new()
    {
        { "dark", "busy" }, { "light", "busy" },
        { "dark", "empty" }, { "light", "empty" },
        { "dark", "paused" }, { "light", "paused" },
        { "dark", "stopped" }, { "light", "stopped" },
        { "dark", "discard" }, { "light", "discard" },
        { "dark", "coverage" }, { "light", "coverage" },
        { "dark", "crowded" }, { "light", "crowded" },
        { "dark", "settling" }, { "light", "settling" },
        { "dark", "held" }, { "light", "held" },
        { "dark", "unreadable" }, { "light", "unreadable" },
    };

    [AvaloniaTheory]
    [MemberData(nameof(Cases))]
    public async Task ActivityRendersInEveryAppearanceAndState(string appearance, string state)
    {
        Application.Current!.RequestedThemeVariant = appearance == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = new MainViewModel(new RenderService(state), new RecordingDesktop(), TimeProvider.System, TimeZoneInfo.Local);

        Task? open = null;
        if (state == "discard")
        {
            await model.RefreshAsync(TestContext.Current.CancellationToken);
            open = model.Activity.DiscardAsync(model.Activity.Recovery.First());
            Assert.NotNull(model.Dialog);
        }
        else
        {
            await model.RefreshAsync(TestContext.Current.CancellationToken);
        }

        var window = new MainWindow { DataContext = model, Width = 1000, Height = state == "crowded" ? 1500 : 680 };
        window.Show();

        var frame = window.CaptureRenderedFrame();

        RenderedWindow.Shows(window, frame, model);
        if (Environment.GetEnvironmentVariable("PDL_SHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            frame.Save(Path.Combine(directory, $"activity-{appearance}-{state}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        window.Close();
        if (open is not null)
        {
            model.Dialog?.DismissCommand.Execute(null);
            await open;
        }
    }

    /// <summary>The service's answers a rendered frame is made from, in the state the case names.</summary>
    private sealed class RenderService(string state) : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            if (state == "stopped" && operation == "status")
            {
                return Task.FromResult<ServiceAnswer?>(null);
            }

            JsonNode result = operation switch
            {
                "status" => state switch
                {
                    "paused" => new JsonArray(Root(1, "paused", "Paused until 2026-10-22T07:00:00Z", 0)),
                    "busy" or "discard" => new JsonArray(Root(1, "up_to_date", null, 1), Root(2, "pending", null, 0)),
                    "coverage" => new JsonArray(Covered()),
                    "crowded" => new JsonArray(Crowded()),
                    "settling" => new JsonArray(Settling()),
                    "held" => new JsonArray(Held()),
                    "unreadable" => new JsonArray(new JsonObject { ["root_id"] = "one", ["state"] = 5, ["path"] = new JsonArray("x"), ["failures"] = new JsonObject() }),
                    _ => new JsonArray(Root(1, "up_to_date", null, 0)),
                },
                "account" => new JsonObject { ["address"] = "person@example.invalid", ["used_bytes"] = 214_748_364_800L, ["max_bytes"] = 536_870_912_000L },
                "activity" => state is "busy" or "discard" ? Busy() : state == "crowded" ? CrowdedActivity() : new JsonArray(),
                "conflicts" when state == "crowded" => CrowdedConflicts(),
                "recovery" when state == "crowded" => new JsonArray(Kept("20261030T200601Z-5e1d7a3c", $"{Deep}/Website_Redesign/Project_Plan.md", 12_559L)),
                "conflicts" => state is "busy" or "discard" ? new JsonArray(new JsonObject
                {
                    ["id"] = 7L,
                    ["root_id"] = 1,
                    ["kind"] = "edit_conflict",
                    ["original_path"] = "notes.txt",
                    ["recovery_path"] = ".ProtonDriveLinux/Recovery/entry-1/notes (kept copy)",
                    ["recorded_at"] = "2026-10-21T10:00:00Z",
                    ["local_sha1"] = "3a5f9c1f0e7d4b2a",
                    ["remote_sha1"] = "9d2e6b8a1f4c7e3b",
                    ["actions"] = new JsonArray("resolve_conflict:restore", "resolve_conflict:keep_both", "export_recovery", "discard_recovery"),
                }) : new JsonArray(),
                "recovery" => state is "busy" or "discard" ? new JsonArray(new JsonObject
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
                }) : new JsonArray(),
                _ => new JsonObject(),
            };
            return Task.FromResult<ServiceAnswer?>(new ServiceAnswer("completed", result, null, null));
        }

        /// <summary>A folder up to date that leaves items out, one of each common kind.</summary>
        private static JsonObject Covered()
        {
            var root = Root(1, "up_to_date", null, 0);
            root["coverage"] = new JsonArray(
                new JsonObject { ["relative_path"] = "build", ["kind"] = "excluded" },
                new JsonObject { ["relative_path"] = "photos/latest", ["kind"] = "unsupported_object" },
                new JsonObject { ["relative_path"] = "reports/~$q3.docx", ["kind"] = "temporary_name" },
                new JsonObject { ["relative_path"] = "Notes.txt", ["kind"] = "case_collision" });
            return root;
        }

        /// <summary>A whole drive still settling after its pass ran its budget, with the reason and the time it last settled.</summary>
        private static JsonObject Settling()
        {
            var root = Root(1, "pending", "The pass used all 40 engine passes it is given before the root settled, with changes on Proton still to read, changes still to apply, 2 items under way; the next pass continues", 0);
            root["path"] = "/mnt/archive";
            root["last_settled_at"] = "2026-10-31T11:11:00+00:00";
            root["pass_ended_at"] = "2026-11-02T04:12:00+00:00";
            return root;
        }

        /// <summary>A drive whose only outstanding work is new files held while their writers form them, with the service's reason.</summary>
        private static JsonObject Held()
        {
            var root = Root(1, "pending", "3 new files are held while being written, and each is synchronised once its writer closes it, or at the latest after a minute, or an hour for an editor's temporary save file", 0);
            root["path"] = "/mnt/archive";
            root["last_settled_at"] = "2026-11-02T17:40:00+00:00";
            root["pass_ended_at"] = "2026-11-02T17:52:00+00:00";
            return root;
        }

        private const string Deep = "Projects/Studio/Work/Active";

        /// <summary>
        /// A whole drive as one folder, the shape of a busy one: deep paths, a failure reported by its code alone, many
        /// links and temporary files not synchronised, and a few excluded folders.
        /// </summary>
        private static JsonObject Crowded()
        {
            var root = Root(1, "pending", null, 0);
            root["path"] = "/mnt/archive";
            root["failures"] = new JsonArray(new JsonObject
            {
                ["path"] = $"{Deep}/Website_Redesign/Project_Plan.md",
                ["side"] = "Remote",
                ["code"] = "identity_mismatch",
            });
            var gaps = new JsonArray();
            for (var index = 0; index < 150; index++)
            {
                gaps.Add(new JsonObject { ["relative_path"] = $"Projects/Mobile/Reference/Repositories/ios-client/Pods/Headers/Private/TrustKit/Header{index:D3}.h", ["kind"] = "unsupported_object" });
            }

            gaps.Add(new JsonObject { ["relative_path"] = "Documents/Coursework/.~lock.Essay Draft.docx#", ["kind"] = "temporary_name" });
            gaps.Add(new JsonObject { ["relative_path"] = "Miscellaneous", ["kind"] = "excluded" });
            gaps.Add(new JsonObject { ["relative_path"] = "System Volume Information", ["kind"] = "excluded" });
            root["coverage"] = gaps;
            return root;
        }

        private static JsonArray CrowdedActivity() => new(new JsonObject
        {
            ["root_id"] = 1,
            ["in_progress"] = new JsonArray(Item($"{Deep}/Data_Pipeline/Logs/suite_run.log", "Remote", "Upload", "InProgress", 5_084L, 0.6)),
            ["recent"] = new JsonArray(
                Item($"{Deep}/Website_Redesign/Project_Plan.md", "Remote", "Upload", "Succeeded", 13_788L, 1.0),
                Item("Notes/Meetings/Weekly_Review.md", "Remote", "Upload", "Succeeded", 123_604L, 1.0)),
        });

        private static JsonArray CrowdedConflicts() => new(
            Conflict(19, "engine-conflict", $"{Deep}/Data_Pipeline/Checks/check_metrics.py", $"{Deep}/Data_Pipeline/Checks/check_metrics (# Name clash 2026-10-30 4auam4C #).py", null, null, "resolve_conflict:keep_both"),
            Conflict(21, "web-deletion", $"{Deep}/Website_Redesign/Project_Plan.md", ".ProtonDriveLinux/Recovery/20261030T200601Z-5e1d7a3c/Project_Plan.md", "0123456789abcdef0123456789abcdef01234567", "fedcba9876543210fedcba9876543210fedcba98", "resolve_conflict:restore", "export_recovery", "discard_recovery"));

        private static JsonObject Conflict(long id, string kind, string original, string kept, string? local, string? remote, params string[] actions) => new()
        {
            ["id"] = id,
            ["root_id"] = 1,
            ["kind"] = kind,
            ["original_path"] = original,
            ["recovery_path"] = kept,
            ["recorded_at"] = "2026-10-30T20:06:02Z",
            ["local_sha1"] = local,
            ["remote_sha1"] = remote,
            ["actions"] = new JsonArray([.. actions.Select(action => (JsonNode)action)]),
        };

        private static JsonObject Kept(string id, string original, long size) => new()
        {
            ["id"] = id,
            ["object_path"] = $".ProtonDriveLinux/Recovery/{id}/{original.Split('/')[^1]}",
            ["manifest"] = new JsonObject
            {
                ["original_path"] = original,
                ["identity"] = 5L,
                ["is_directory"] = false,
                ["size"] = size,
                ["last_write_time_utc"] = "2026-10-30T20:05:26Z",
                ["recovered_at_utc"] = "2026-10-30T20:06:01Z",
                ["reason"] = "unique_bytes_before_web_deletion",
            },
        };

        /// <summary>Work under way, work finished, and work that failed.</summary>
        private static JsonArray Busy() => new(new JsonObject
        {
            ["root_id"] = 1,
            ["in_progress"] = new JsonArray(
                Item("docs/report.docx", "Remote", "Upload", "InProgress", 4_400_000L, 0.45),
                Item("photos/holiday.jpg", "Local", "Download", "InProgress", 12_800_000L, 0.7)),
            ["recent"] = new JsonArray(
                Item("photos/beach.jpg", "Local", "Download", "Succeeded", 8_100_000L, 1.0),
                Item("docs/older.docx", "Remote", "Upload", "Failed", 2_048L, 0.0)),
        });

        private static JsonObject Item(string path, string side, string kind, string status, long size, double progress) => new()
        {
            ["path"] = path,
            ["side"] = side,
            ["kind"] = kind,
            ["status"] = status,
            ["size"] = size,
            ["progress"] = progress,
            ["at"] = "2026-10-21T11:30:00Z",
        };

        private static JsonObject Root(int id, string state, string? reason, int failures) => new()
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
    }
}
