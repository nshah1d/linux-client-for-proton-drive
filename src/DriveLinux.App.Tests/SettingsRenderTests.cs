using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using DriveLinux.App.Desktop;
using DriveLinux.App.Service;
using DriveLinux.App.ViewModels;
using DriveLinux.App.Views;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// Settings drawn as a person sees it, in each appearance, with the upload limited, the download free and an export
/// written. Each frame must show the page and its status; where PDL_SHOTS names a directory, each frame is saved there.
/// </summary>
public sealed class SettingsRenderTests
{
    public static TheoryData<string> Appearances => ["dark", "light"];

    [AvaloniaTheory]
    [MemberData(nameof(Appearances))]
    public async Task SettingsRendersInEveryAppearance(string appearance)
    {
        Application.Current!.RequestedThemeVariant = appearance == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = new MainViewModel(new SampleService(), new DesktopActions(), TimeProvider.System, TimeZoneInfo.Utc, new On());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        model.Navigation.Single(item => item.Page == AppPage.Settings).IsSelected = true;
        await model.Settings.RefreshAsync(TestContext.Current.CancellationToken);
        await model.Settings.ExportDiagnosticsCommand.ExecuteAsync(null);
        var window = new MainWindow { DataContext = model, Width = 1000, Height = 680 };
        window.Show();

        var frame = window.CaptureRenderedFrame();

        RenderedWindow.Shows(window, frame, model);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => button.DataContext is AboutLinkChoice);
        if (Environment.GetEnvironmentVariable("PDL_SHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            frame.Save(Path.Combine(directory, $"settings-{appearance}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        window.Close();
    }

    private sealed class On : IAutostart
    {
        public bool IsEnabled => true;

        public void SetEnabled(bool enabled)
        {
        }
    }

    private sealed class SampleService : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken) =>
            Task.FromResult<ServiceAnswer?>(operation switch
            {
                "status" => new ServiceAnswer("completed", new JsonArray(new JsonObject { ["root_id"] = 1, ["path"] = "/home/user/Documents", ["state"] = "up_to_date", ["failures"] = new JsonArray() }), null, null),
                "account" => new ServiceAnswer("completed", new JsonObject { ["address"] = "person@example.invalid", ["used_bytes"] = 214_748_364_800L, ["max_bytes"] = 536_870_912_000L }, null, null),
                "bandwidth" => new ServiceAnswer("completed", new JsonObject { ["upload_bytes_per_second"] = 2_097_152L, ["download_bytes_per_second"] = 0L }, null, null),
                "export_diagnostics" => new ServiceAnswer("completed", new JsonObject { ["path"] = "/var/lib/drive-linux/diagnostics/drive-linux-diagnostics-20261021T184500Z.json" }, null, null),
                _ => new ServiceAnswer("completed", new JsonArray(), null, null),
            });
    }
}
