using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DriveLinux.App.Desktop;
using DriveLinux.App.Service;

namespace DriveLinux.App.ViewModels;

/// <summary>
/// Settings: the Windows client's Open on startup, as the desktop's own autostart for the app alone; the service's
/// bandwidth limits, read as they stand and replaced by one admitted change; the diagnostics export, written by the
/// service into its own directory and shown there in the file manager. The limits are read when the page is shown.
/// </summary>
public sealed partial class SettingsViewModel(IServiceClient service, IDialogs dialogs, IDesktopActions desktop, IAutostart autostart) : ObservableObject
{
    /// <summary>The smallest and largest limit the service accepts, in the binary kilobytes the page shows.</summary>
    internal const long FloorKb = 256;
    internal const long CeilingKb = 10L * 1024 * 1024;

    [ObservableProperty]
    private bool _openOnStartup = autostart.IsEnabled;

    [ObservableProperty]
    private bool _limitUpload;

    [ObservableProperty]
    private decimal? _uploadKb = 1024;

    [ObservableProperty]
    private bool _limitDownload;

    [ObservableProperty]
    private decimal? _downloadKb = 1024;

    /// <summary>Whether the limits were read from the service, so they can be saved over what they replace.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveLimitsCommand))]
    private bool _limitsRead;

    [ObservableProperty]
    private string? _exportedTo;

    /// <summary>
    /// Writes or removes the autostart entry only when the choice differs from what the desktop holds. An entry that cannot
    /// be written leaves the choice showing what the desktop holds.
    /// </summary>
    partial void OnOpenOnStartupChanged(bool value)
    {
        if (value == autostart.IsEnabled)
        {
            return;
        }

        try
        {
            autostart.SetEnabled(value);
        }
        catch (ArgumentException)
        {
            OpenOnStartup = autostart.IsEnabled;
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        OpenOnStartup = autostart.IsEnabled;
        var answer = await service.SendAsync("bandwidth", null, null, cancellationToken).ConfigureAwait(true);
        if (answer is not { Completed: true, Result: JsonObject limits })
        {
            LimitsRead = false;
            return;
        }

        (LimitUpload, UploadKb) = Shown(limits.Whole("upload_bytes_per_second") ?? 0, UploadKb);
        (LimitDownload, DownloadKb) = Shown(limits.Whole("download_bytes_per_second") ?? 0, DownloadKb);
        LimitsRead = true;
    }

    /// <summary>Saves both limits in one change; the service refuses a limit outside its range with its own reason.</summary>
    [RelayCommand(CanExecute = nameof(LimitsRead))]
    private async Task SaveLimitsAsync()
    {
        var arguments = new JsonObject
        {
            ["upload_bytes_per_second"] = Sent(LimitUpload, UploadKb),
            ["download_bytes_per_second"] = Sent(LimitDownload, DownloadKb),
        };
        await service.AdmitAsync(dialogs, "set_bandwidth", arguments, "Couldn't save limits").ConfigureAwait(true);
        await RefreshAsync(CancellationToken.None).ConfigureAwait(true);
    }

    /// <summary>Asks the service to write a redacted diagnostics export and shows where it was written.</summary>
    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        var answer = await service.SendAsync("export_diagnostics", null, null, CancellationToken.None).ConfigureAwait(true);
        if (answer is { Completed: true, Result: JsonObject written } && written.Text("path") is { } path)
        {
            ExportedTo = path;
            return;
        }

        ExportedTo = null;
        await dialogs.InformAsync("Couldn't export diagnostics", [ServiceAnswers.Refusal(answer)]).ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenExport()
    {
        if (ExportedTo is { } path && Path.GetDirectoryName(path) is { } folder)
        {
            desktop.OpenFolder(folder);
        }
    }

    /// <summary>A limit as the page shows it: off for none, else on at its speed; an unlimited one keeps the last speed shown.</summary>
    private static (bool Limited, decimal? Kb) Shown(long bytesPerSecond, decimal? previous) =>
        bytesPerSecond == 0 ? (false, previous) : (true, bytesPerSecond / 1024m);

    /// <summary>A limit as the service takes it: 0 for none, else the speed in bytes per second.</summary>
    private static long Sent(bool limited, decimal? kb) =>
        limited && kb is { } speed ? (long)Math.Round(speed * 1024m, MidpointRounding.AwayFromZero) : 0;

    public static string Range => string.Create(CultureInfo.InvariantCulture, $"From {FloorKb} KB/s to {CeilingKb / 1024 / 1024} GB/s");
}
