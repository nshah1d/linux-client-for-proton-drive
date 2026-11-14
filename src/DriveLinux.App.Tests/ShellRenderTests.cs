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
/// The shell drawn as a person sees it, in each appearance and in four statuses of the sidebar: synced, a warning, the
/// service not answering and work under way. A frame must show
/// the page, its status and any dialog; where PDL_SHOTS names a directory, each frame is saved there for the visual
/// pass.
/// </summary>
public sealed class ShellRenderTests
{
    public static TheoryData<string, string> Cases => new()
    {
        { "dark", "synced" }, { "light", "synced" },
        { "dark", "warning" }, { "light", "warning" },
        { "dark", "stopped" }, { "light", "stopped" },
        { "dark", "working" }, { "light", "working" },
    };

    [AvaloniaTheory]
    [MemberData(nameof(Cases))]
    public async Task TheShellRendersInEveryAppearanceAndStatus(string appearance, string status)
    {
        Application.Current!.RequestedThemeVariant = appearance == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = new MainViewModel(new SampleService(status));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        if (status == "working")
        {
            model.WorkingDetail = MainViewModel.WorkingOn("add_root");
        }

        var window = new MainWindow { DataContext = model, Width = 1000, Height = 680 };
        window.Show();

        var frame = window.CaptureRenderedFrame();

        RenderedWindow.Shows(window, frame, model, model.WorkingDetail);
        if (Environment.GetEnvironmentVariable("PDL_SHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            frame.Save(Path.Combine(directory, $"shell-{appearance}-{status}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        window.Close();
    }

    /// <summary>A service answering with fixed roots and storage, or not at all.</summary>
    private sealed class SampleService(string status) : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            if (status == "stopped")
            {
                return Task.FromResult<ServiceAnswer?>(null);
            }

            JsonNode result = operation switch
            {
                "status" => new JsonArray(
                    new JsonObject { ["root_id"] = 1, ["path"] = "/home/user/Documents", ["state"] = "up_to_date", ["failures"] = new JsonArray() },
                    new JsonObject
                    {
                        ["root_id"] = 2,
                        ["path"] = "/home/user/Pictures",
                        ["state"] = "up_to_date",
                        ["failures"] = status == "warning" ? new JsonArray(new JsonObject { ["path"] = "holiday.jpg" }) : new JsonArray(),
                    }),
                "account" => new JsonObject { ["address"] = "person@example.invalid", ["used_bytes"] = 214_748_364_800L, ["max_bytes"] = 536_870_912_000L },
                _ => new JsonObject(),
            };
            return Task.FromResult<ServiceAnswer?>(new ServiceAnswer("completed", result, null, null));
        }
    }
}
