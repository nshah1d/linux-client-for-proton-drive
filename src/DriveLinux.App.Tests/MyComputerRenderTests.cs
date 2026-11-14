using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using DriveLinux.App.Service;
using DriveLinux.App.ViewModels;
using DriveLinux.App.Views;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// My computer drawn as a person sees it, in each appearance and in each of its states: the folder list with the five
/// folder states it can hold at once, the page with no folder, the add-folder panel and a removal's confirmation. A frame must
/// show the page, its status and any dialog; where PDL_SHOTS names a directory, each frame is saved there for the
/// visual pass.
/// </summary>
public sealed class MyComputerRenderTests
{
    public static TheoryData<string, string> Cases => new()
    {
        { "dark", "folders" }, { "light", "folders" },
        { "dark", "empty" }, { "light", "empty" },
        { "dark", "adding" }, { "light", "adding" },
        { "dark", "removing" }, { "light", "removing" },
    };

    [AvaloniaTheory]
    [MemberData(nameof(Cases))]
    public async Task MyComputerRendersInEveryAppearanceAndState(string appearance, string state)
    {
        Application.Current!.RequestedThemeVariant = appearance == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = new MainViewModel(new RenderService(state), new RecordingDesktop(), TimeProvider.System, TimeZoneInfo.Local);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        model.Navigation.Single(item => item.Page == AppPage.MyComputer).IsSelected = true;

        Task? open = null;
        if (state == "adding")
        {
            await model.MyComputer.BeginAddAsync("/home/user/New folder");
        }
        else if (state == "removing")
        {
            open = model.MyComputer.RemoveAsync(model.MyComputer.Folders.Single(folder => folder.RootId == 1));
            Assert.NotNull(model.Dialog);
        }

        var window = new MainWindow { DataContext = model, Width = 1000, Height = 680 };
        window.Show();

        var frame = window.CaptureRenderedFrame();

        RenderedWindow.Shows(window, frame, model);
        if (Environment.GetEnvironmentVariable("PDL_SHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            frame.Save(Path.Combine(directory, $"my-computer-{appearance}-{state}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        window.Close();
        if (open is not null)
        {
            model.Dialog?.DismissCommand.Execute(null);
            await open;
        }
    }

    /// <summary>A remote folder that does not exist yet is created when the root is added, and the person adding one reads that in the panel as drawn.</summary>
    [AvaloniaFact]
    public async Task TheAddFolderCaptionSaysAMissingRemoteFolderIsCreated()
    {
        var model = new MainViewModel(new RenderService("adding"), new RecordingDesktop(), TimeProvider.System, TimeZoneInfo.Local);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        model.Navigation.Single(item => item.Page == AppPage.MyComputer).IsSelected = true;
        await model.MyComputer.BeginAddAsync("/home/user/New folder");
        var window = new MainWindow { DataContext = model, Width = 1000, Height = 680 };
        window.Show();
        window.CaptureRenderedFrame();

        var shown = window.GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible).Select(block => block.Text ?? string.Empty).ToList();
        window.Close();

        Assert.Contains(shown, text => text.Contains("Any missing folders will be created when you add it", StringComparison.Ordinal));
        Assert.DoesNotContain(shown, text => text.Contains("must already exist", StringComparison.Ordinal));
    }

    /// <summary>The service's answers a rendered frame is made from, in the state the case names.</summary>
    private sealed class RenderService(string state) : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            JsonNode result = operation switch
            {
                "status" => state == "empty" ? new JsonArray() : Folders(),
                "account" => new JsonObject { ["address"] = "person@example.invalid", ["used_bytes"] = 214_748_364_800L, ["max_bytes"] = 536_870_912_000L },
                "shares" => new JsonArray(new JsonObject { ["name"] = "Team documents", ["usable"] = true }),
                "plan_remove_root" => new JsonObject
                {
                    ["plan"] = new JsonObject
                    {
                        ["open_conflicts"] = new JsonArray(new JsonObject { ["path"] = "both.txt" }),
                        ["recovery_entries"] = new JsonArray(new JsonObject { ["path"] = "kept/one" }, new JsonObject { ["path"] = "kept/two" }),
                    },
                    ["digest"] = "the plan's digest",
                },
                _ => new JsonObject(),
            };
            return Task.FromResult<ServiceAnswer?>(new ServiceAnswer("completed", result, null, null));
        }

        /// <summary>
        /// The five folder states the page can hold at once: synced with items it leaves out, synchronising with the reason it
        /// waits, paused until a time, failing and not found.
        /// </summary>
        private static JsonArray Folders() => new(
            new JsonObject
            {
                ["root_id"] = 1,
                ["path"] = "/home/user/Documents",
                ["state"] = "up_to_date",
                ["failures"] = new JsonArray(),
                ["coverage"] = new JsonArray(new JsonObject { ["relative_path"] = "build", ["kind"] = "excluded" }, new JsonObject { ["relative_path"] = "latest", ["kind"] = "unsupported_object" }),
            },
            new JsonObject { ["root_id"] = 2, ["path"] = "/home/user/Pictures", ["state"] = "pending", ["reason"] = "Proton's certificate was refused, so the pass ended; it runs again at the next interval" },
            new JsonObject { ["root_id"] = 3, ["path"] = "/home/user/Music", ["state"] = "paused", ["reason"] = "Paused until 2026-10-22T07:00:00Z" },
            new JsonObject
            {
                ["root_id"] = 4,
                ["path"] = "/home/user/Videos",
                ["state"] = "up_to_date",
                ["failures"] = new JsonArray(new JsonObject { ["path"] = "holiday.mp4" }, new JsonObject { ["path"] = "rough-cut.mp4" }),
            },
            new JsonObject { ["root_id"] = 5, ["path"] = "/home/user/Archives", ["state"] = "source_unavailable", ["reason"] = "The folder is not on this computer" });
    }
}
