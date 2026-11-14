using System.Text.Json.Nodes;
using DriveLinux.App.Desktop;
using DriveLinux.App.Service;
using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// Settings: the limits read as the service holds them and saved in exact bytes per second with a key, a refusal shown
/// with the service's reason, the autostart entry written and removed, and the diagnostics export shown and opened.
/// </summary>
public sealed class SettingsTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A limit of 0 reads as off; a limit in bytes per second reads as on at its speed in kilobytes.</summary>
    [Fact]
    public async Task TheLimitsAreReadAsTheServiceHoldsThem()
    {
        var service = new Recording { Upload = 524_288, Download = 0 };
        var page = new SettingsViewModel(service, new Dialogs(), new RecordingDesktop(), new MemoryAutostart());

        await page.RefreshAsync(Cancel);

        Assert.Equal((true, true, 512m, false), (page.LimitsRead, page.LimitUpload, page.UploadKb, page.LimitDownload));
    }

    /// <summary>Saving sends both limits in one change, an unlimited one as 0, the other in bytes per second, with a key.</summary>
    [Fact]
    public async Task SavingSendsBothLimitsInBytesPerSecondWithAKey()
    {
        var service = new Recording();
        var page = new SettingsViewModel(service, new Dialogs(), new RecordingDesktop(), new MemoryAutostart());
        await page.RefreshAsync(Cancel);

        page.LimitUpload = true;
        page.UploadKb = 2048;
        page.LimitDownload = false;
        await page.SaveLimitsCommand.ExecuteAsync(null);

        var (arguments, key) = Assert.Single(service.Sets);
        Assert.Equal((2_097_152L, 0L), (arguments["upload_bytes_per_second"]!.GetValue<long>(), arguments["download_bytes_per_second"]!.GetValue<long>()));
        Assert.False(string.IsNullOrEmpty(key));
    }

    /// <summary>A limit the service refuses is shown with its reason, and the page reads the limits again.</summary>
    [Fact]
    public async Task ARefusedLimitIsShownWithTheServicesReason()
    {
        var service = new Recording { RefuseSet = true };
        var dialogs = new Dialogs();
        var page = new SettingsViewModel(service, dialogs, new RecordingDesktop(), new MemoryAutostart());
        await page.RefreshAsync(Cancel);

        await page.SaveLimitsCommand.ExecuteAsync(null);

        Assert.Equal(("Couldn't save limits", "A limit is 0 for none"), (dialogs.Title, dialogs.Line));
        Assert.Equal(2, service.Reads);
    }

    /// <summary>Turning Open on startup on writes the desktop's autostart entry, quoted, and turning it off removes it.</summary>
    [Fact]
    public void OpenOnStartupWritesAndRemovesTheAutostartEntry()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-autostart-").FullName;
        try
        {
            var autostart = new XdgAutostart(Path.Combine(directory, "autostart"), "/opt/drive linux/app");
            var page = new SettingsViewModel(new Recording(), new Dialogs(), new RecordingDesktop(), autostart);

            page.OpenOnStartup = true;
            var entry = File.ReadAllText(Path.Combine(directory, "autostart", "proton-drive-linux.desktop"));
            Assert.Contains("Exec=\"/opt/drive linux/app\"\n", entry, StringComparison.Ordinal);
            Assert.True(autostart.IsEnabled);

            page.OpenOnStartup = false;
            Assert.False(autostart.IsEnabled);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// The app's own autostart entry opens it through the installed launcher's app command, never through the process's
    /// executable, which is the runtime's host and cannot open the app by itself.
    /// </summary>
    [Fact]
    public void TheAutostartEntryOpensTheAppThroughTheInstalledLauncher()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-autostart-").FullName;
        var before = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", directory);
            XdgAutostart.ForThisUser().SetEnabled(true);

            var entry = File.ReadAllText(Path.Combine(directory, "autostart", "proton-drive-linux.desktop"));
            Assert.Contains("Exec=\"/opt/drive-linux/drive-linux\" \"app\"\n", entry, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", before);
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The characters a desktop entry reserves inside quotes are escaped, backslashes doubled again, and % doubled.</summary>
    [Fact]
    public void AnExecArgumentIsQuotedAsTheSpecificationRequires() =>
        Assert.Equal("\"/a \\\\$b\\\\`c\\\\\\\\d %%e\\\\\"f\"", XdgAutostart.QuotedArgument("/a $b`c\\d %e\"f"));

    /// <summary>
    /// An executable path holding a line break, or any control character, writes no autostart entry, and the choice shows
    /// what the desktop holds.
    /// </summary>
    [Fact]
    public void AnExecutablePathWithAControlCharacterWritesNoEntry()
    {
        var directory = Directory.CreateTempSubdirectory("pdl-autostart-").FullName;
        try
        {
            var autostart = new XdgAutostart(Path.Combine(directory, "autostart"), "/opt/app\nX-Injected=true");
            var page = new SettingsViewModel(new Recording(), new Dialogs(), new RecordingDesktop(), autostart);

            page.OpenOnStartup = true;

            Assert.False(page.OpenOnStartup);
            Assert.False(autostart.IsEnabled);
            Assert.False(Directory.Exists(Path.Combine(directory, "autostart")));
            Assert.Throws<ArgumentException>(() => XdgAutostart.QuotedArgument("/a\tb"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>An export is shown by its path and opened by its folder; a refused one is shown with the reason.</summary>
    [Fact]
    public async Task TheExportIsShownAndOpened()
    {
        var desktop = new RecordingDesktop();
        var page = new SettingsViewModel(new Recording(), new Dialogs(), desktop, new MemoryAutostart());

        await page.ExportDiagnosticsCommand.ExecuteAsync(null);
        page.OpenExportCommand.Execute(null);

        Assert.Equal("/var/lib/drive-linux/diagnostics/export.json", page.ExportedTo);
        Assert.Equal(["/var/lib/drive-linux/diagnostics"], desktop.Opened);

        var dialogs = new Dialogs();
        var refused = new SettingsViewModel(new Recording { RefuseExport = true }, dialogs, new RecordingDesktop(), new MemoryAutostart());
        await refused.ExportDiagnosticsCommand.ExecuteAsync(null);
        Assert.Equal((null, "Couldn't export diagnostics", "A secret survived redaction"), (refused.ExportedTo, dialogs.Title, dialogs.Line));
    }

    private sealed class Recording : IServiceClient
    {
        public long Upload { get; init; }

        public long Download { get; init; }

        public bool RefuseSet { get; init; }

        public bool RefuseExport { get; init; }

        public int Reads { get; private set; }

        public List<(JsonObject Arguments, string? Key)> Sets { get; } = [];

        public Task<ServiceAnswer?> SendAsync(string operation, JsonObject? arguments, string? idempotencyKey, CancellationToken cancellationToken)
        {
            ServiceAnswer answer = operation switch
            {
                "bandwidth" => Read(),
                "set_bandwidth" when RefuseSet => new ServiceAnswer("refused", null, "invalid_limit", "A limit is 0 for none"),
                "set_bandwidth" => Set(arguments!, idempotencyKey),
                "export_diagnostics" when RefuseExport => new ServiceAnswer("refused", null, "export_failed", "A secret survived redaction"),
                "export_diagnostics" => new ServiceAnswer("completed", new JsonObject { ["path"] = "/var/lib/drive-linux/diagnostics/export.json" }, null, null),
                _ => new ServiceAnswer("completed", new JsonObject(), null, null),
            };
            return Task.FromResult<ServiceAnswer?>(answer);
        }

        private ServiceAnswer Read()
        {
            Reads++;
            return new ServiceAnswer("completed", new JsonObject { ["upload_bytes_per_second"] = Upload, ["download_bytes_per_second"] = Download }, null, null);
        }

        private ServiceAnswer Set(JsonObject arguments, string? key)
        {
            Sets.Add(((JsonObject)arguments.DeepClone(), key));
            return new ServiceAnswer("accepted", new JsonObject { ["state"] = "Completed" }, null, null);
        }
    }

    private sealed class Dialogs : IDialogs
    {
        public string? Title { get; private set; }

        public string? Line { get; private set; }

        public Task<bool> ConfirmAsync(string title, IReadOnlyList<string> lines, string confirm) => Task.FromResult(true);

        public Task InformAsync(string title, IReadOnlyList<string> lines)
        {
            (Title, Line) = (title, lines[0]);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryAutostart : IAutostart
    {
        public bool IsEnabled { get; private set; }

        public void SetEnabled(bool enabled) => IsEnabled = enabled;
    }
}
