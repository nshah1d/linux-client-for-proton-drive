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
/// Shared with me drawn as a person sees it, in each appearance: with shares, one of them unusable, with the shares
/// unreadable, and with nothing shared. A frame must show the page, its status and any dialog; where PDL_SHOTS names a
/// directory, each frame is saved there.
/// </summary>
public sealed class SharedWithMeRenderTests
{
    public static TheoryData<string, string> Cases => new()
    {
        { "dark", "shares" }, { "light", "shares" },
        { "dark", "failed" }, { "light", "failed" },
        { "dark", "empty" }, { "light", "empty" },
    };

    [AvaloniaTheory]
    [MemberData(nameof(Cases))]
    public async Task SharedWithMeRendersInEveryAppearanceAndState(string appearance, string state)
    {
        Application.Current!.RequestedThemeVariant = appearance == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = new MainViewModel(new SampleService(state));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        model.Navigation.Single(item => item.Page == AppPage.SharedWithMe).IsSelected = true;
        await model.SharedWithMe.RefreshAsync(TestContext.Current.CancellationToken);
        var window = new MainWindow { DataContext = model, Width = 1000, Height = 680 };
        window.Show();

        var frame = window.CaptureRenderedFrame();

        RenderedWindow.Shows(window, frame, model);
        if (Environment.GetEnvironmentVariable("PDL_SHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            frame.Save(Path.Combine(directory, $"shared-{appearance}-{state}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        window.Close();
    }

    /// <summary>A service answering one synced root and the account, and the shares the state names.</summary>
    private sealed class SampleService(string state) : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken) =>
            Task.FromResult<ServiceAnswer?>(operation switch
            {
                "status" => new ServiceAnswer("completed", new JsonArray(new JsonObject { ["root_id"] = 1, ["path"] = "/home/user/Documents", ["state"] = "up_to_date", ["failures"] = new JsonArray() }), null, null),
                "account" => new ServiceAnswer("completed", new JsonObject { ["address"] = "person@example.invalid", ["used_bytes"] = 214_748_364_800L, ["max_bytes"] = 536_870_912_000L }, null, null),
                "shares" when state == "failed" => new ServiceAnswer("refused", null, "remote_unavailable", "The shares could not be read from Proton: the connection timed out"),
                "shares" when state == "empty" => new ServiceAnswer("completed", new JsonArray(), null, null),
                "shares" => new ServiceAnswer("completed", new JsonArray(
                    new JsonObject { ["name"] = "Team projects", ["usable"] = true, ["reason"] = null },
                    new JsonObject { ["name"] = "Family photos", ["usable"] = true, ["reason"] = null },
                    new JsonObject { ["name"] = "Old archive", ["usable"] = false, ["reason"] = "This folder is in Trash" }), null, null),
                _ => new ServiceAnswer("completed", new JsonArray(), null, null),
            });
    }
}
