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
/// Account drawn as a person sees it, in each appearance and signed in and signed out: the name, address and storage
/// with Proton's pages while signed in, and the sign-in the terminal runs while signed out. A frame must show the page,
/// its status and any dialog; where PDL_SHOTS names a directory, each frame is saved there for the visual pass.
/// </summary>
public sealed class AccountRenderTests
{
    public static TheoryData<string, string> Cases => new()
    {
        { "dark", "signed-in" }, { "light", "signed-in" },
        { "dark", "signed-out" }, { "light", "signed-out" },
    };

    [AvaloniaTheory]
    [MemberData(nameof(Cases))]
    public async Task AccountRendersInEveryAppearanceAndState(string appearance, string state)
    {
        Application.Current!.RequestedThemeVariant = appearance == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = new MainViewModel(new SampleService(state), new RecordingDesktop(), TimeProvider.System, TimeZoneInfo.Utc);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        model.Navigation.Single(item => item.Page == AppPage.Account).IsSelected = true;
        await model.Account.RefreshAsync(TestContext.Current.CancellationToken);
        var window = new MainWindow { DataContext = model, Width = 1000, Height = 680 };
        window.Show();

        var frame = window.CaptureRenderedFrame();

        RenderedWindow.Shows(window, frame, model);
        if (Environment.GetEnvironmentVariable("PDL_SHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            frame.Save(Path.Combine(directory, $"account-{appearance}-{state}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        window.Close();
    }

    /// <summary>The service's answers a rendered frame is made from, in the state the case names.</summary>
    private sealed class SampleService(string state) : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken) =>
            Task.FromResult<ServiceAnswer?>(operation switch
            {
                "status" => new ServiceAnswer("completed", new JsonArray(new JsonObject
                {
                    ["root_id"] = 1,
                    ["path"] = "/home/user/Documents",
                    ["state"] = state == "signed-out" ? "signed_out" : "up_to_date",
                    ["failures"] = new JsonArray(),
                }), null, null),
                "account" => new ServiceAnswer("completed", new JsonObject
                {
                    ["display_name"] = "Test Person",
                    ["address"] = "person@example.invalid",
                    ["used_bytes"] = 214_748_364_800L,
                    ["max_bytes"] = 536_870_912_000L,
                }, null, null),
                "activity" or "conflicts" or "recovery" => new ServiceAnswer("completed", new JsonArray(), null, null),
                _ => new ServiceAnswer("completed", new JsonArray(), null, null),
            });
    }
}
