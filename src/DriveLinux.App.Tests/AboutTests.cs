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
/// About: the app's profile with the credit and its links, the service's version and protocol as it answers them, the
/// app's own version, and the third-party statement.
/// </summary>
public sealed class AboutTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>The service's answer gives its version and protocol; no answer says the service is not running.</summary>
    [Fact]
    public async Task TheVersionsAreReadFromTheService()
    {
        var page = new AboutViewModel(new SampleService(running: true), new RecordingDesktop());
        await page.RefreshAsync(Cancel);
        Assert.Equal(("0.4.2+abc123", "1"), (page.ServiceVersion, page.Protocol));
        Assert.False(string.IsNullOrEmpty(page.AppVersion));
        Assert.Equal("This is a third-party application not officially supported by Proton.", AboutViewModel.Disclaimer);

        var stopped = new AboutViewModel(new SampleService(running: false), new RecordingDesktop());
        await stopped.RefreshAsync(Cancel);
        Assert.Equal(("Sync service isn't responding", (string?)null), (stopped.ServiceVersion, stopped.Protocol));
    }

    /// <summary>
    /// The profile names the app and carries the credit and the four links in their order, each opening its own address
    /// in the desktop's browser, and Ko-fi alone is the support link drawn in the accent colour.
    /// </summary>
    [Fact]
    public void TheProfileOpensEachLinkInItsOrder()
    {
        var desktop = new RecordingDesktop();
        var page = new AboutViewModel(new SampleService(running: true), desktop);

        foreach (var link in page.Links)
        {
            link.Open.Execute(null);
        }

        Assert.Equal("Linux Client for Proton Drive", AboutViewModel.Name);
        Assert.Equal("Made by Nauman Shahid.", About.Credit);
        Assert.Equal(["nauman.cc", "GitHub", "LinkedIn", "Support on Ko-fi"], page.Links.Select(link => link.Label));
        Assert.Equal(["https://www.nauman.cc", "https://github.com/nshah1d", "https://www.linkedin.com/in/nshah1d/", "https://ko-fi.com/nshah1d"], desktop.Addresses.Select(address => address.OriginalString));
        Assert.Equal([false, false, false, true], page.Links.Select(link => link.Support));
    }

    public static TheoryData<string> Appearances => ["dark", "light"];

    /// <summary>
    /// About drawn as a person sees it, in each appearance, with the profile's four links as chips and Ko-fi alone in the
    /// accent colour; where PDL_SHOTS names a directory, each frame is saved there.
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(Appearances))]
    public async Task AboutRendersInEveryAppearance(string appearance)
    {
        Application.Current!.RequestedThemeVariant = appearance == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var model = new MainViewModel(new SampleService(running: true), new DesktopActions(), TimeProvider.System, TimeZoneInfo.Utc, new Off());
        await model.RefreshAsync(Cancel);
        model.Navigation.Single(item => item.Page == AppPage.About).IsSelected = true;
        await model.About.RefreshAsync(Cancel);
        var window = new MainWindow { DataContext = model, Width = 1000, Height = 680 };
        window.Show();

        var frame = window.CaptureRenderedFrame();

        Assert.NotNull(frame);
        var chips = window.GetVisualDescendants().OfType<Button>().Where(button => button.DataContext is AboutLinkChoice).ToList();
        Assert.Equal(["nauman.cc", "GitHub", "LinkedIn", "Support on Ko-fi"], chips.Select(chip => chip.Content as string));
        Assert.Equal([false, false, false, true], chips.Select(chip => chip.Classes.Contains("accent")));
        if (Environment.GetEnvironmentVariable("PDL_SHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            frame.Save(Path.Combine(directory, $"about-{appearance}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        window.Close();
    }

    private sealed class Off : IAutostart
    {
        public bool IsEnabled => false;

        public void SetEnabled(bool enabled)
        {
        }
    }

    private sealed class SampleService(bool running) : IServiceClient
    {
        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken) =>
            Task.FromResult<ServiceAnswer?>(!running ? null : operation switch
            {
                "version" => new ServiceAnswer("completed", new JsonObject { ["protocol"] = 1, ["service"] = "0.4.2+abc123" }, null, null),
                "status" => new ServiceAnswer("completed", new JsonArray(new JsonObject { ["root_id"] = 1, ["path"] = "/home/user/Documents", ["state"] = "up_to_date", ["failures"] = new JsonArray() }), null, null),
                "account" => new ServiceAnswer("completed", new JsonObject { ["address"] = "person@example.invalid", ["used_bytes"] = 214_748_364_800L, ["max_bytes"] = 536_870_912_000L }, null, null),
                _ => new ServiceAnswer("completed", new JsonArray(), null, null),
            });
    }
}
