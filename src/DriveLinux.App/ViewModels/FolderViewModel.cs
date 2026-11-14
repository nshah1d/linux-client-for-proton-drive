using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DriveLinux.App.Service;

namespace DriveLinux.App.ViewModels;

/// <summary>
/// One synchronised folder as My computer lists it: its name and path, one line of state in Proton's wording, and beneath
/// it the service's own reason where the state has one, the items failing, or else how many of its items are not
/// synchronised, which Activity lists. It is updated in place from each status read, so a menu open on it stays open.
/// </summary>
public sealed partial class FolderViewModel : ObservableObject
{
    public FolderViewModel(int rootId, IFolderActions actions)
    {
        RootId = rootId;
        OpenCommand = new RelayCommand(() => actions.Open(this));
        ResumeCommand = new AsyncRelayCommand(() => actions.ResumeAsync(this));
        RemoveCommand = new AsyncRelayCommand(() => actions.RemoveAsync(this));
        PauseOptions = [.. PauseChoice.All.Select(choice => new FolderPause(choice.Label, new AsyncRelayCommand(() => actions.PauseAsync(this, choice))))];
    }

    public int RootId { get; }

    public IRelayCommand OpenCommand { get; }

    public IAsyncRelayCommand ResumeCommand { get; }

    public IAsyncRelayCommand RemoveCommand { get; }

    /// <summary>The Windows client's pauses, each sending this folder's pause with its end.</summary>
    public IReadOnlyList<FolderPause> PauseOptions { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name))]
    private string _path = string.Empty;

    [ObservableProperty]
    private string _stateText = string.Empty;

    [ObservableProperty]
    private string? _detail;

    [ObservableProperty]
    private string _iconKey = "Icon.Status.Synchronizing";

    [ObservableProperty]
    private string _brushKey = "Brush.Primary";

    [ObservableProperty]
    private bool _isPaused;

    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('/')) is { Length: > 0 } name ? name : Path;

    /// <summary>Takes one root's status as the service answers it.</summary>
    public void Update(JsonObject status, TimeZoneInfo zone)
    {
        Path = status.Text("path") ?? string.Empty;
        var state = status.Text("state") ?? string.Empty;
        var reason = status.Text("reason");
        var failures = status["failures"] is JsonArray list ? list.Count : 0;
        IsPaused = state == "paused";
        (StateText, IconKey, BrushKey) = state switch
        {
            "up_to_date" when failures > 0 => (Failed(failures), "Icon.Status.Warning", "Brush.Warning"),
            "up_to_date" => ("Up to date", "Icon.Status.Synchronized", "Brush.Positive"),
            "pending" when status.Flag("offline") is true => ("Offline", "Icon.Status.Offline", "Brush.Warning"),
            "pending" => ("Syncing", "Icon.Status.Synchronizing", "Brush.Primary"),
            "starting" => ("Starting", "Icon.Status.Synchronizing", "Brush.Primary"),
            "paused" => (Paused(reason, zone), "Icon.Fluent.Pause", "Brush.Primary"),
            "signed_out" => ("Signed out", "Icon.Status.Error", "Brush.Negative"),
            "remote_unreachable" => ("Proton Drive folder unavailable", "Icon.Status.Warning", "Brush.Warning"),
            "changes_refused" => ("Proton Drive refused changes", "Icon.Status.Warning", "Brush.Warning"),
            "beyond_supported_size" => ("Too many files to sync", "Icon.Status.Warning", "Brush.Warning"),
            "source_unavailable" => ("Synced folder missing", "Icon.Status.Error", "Brush.Negative"),
            "storage_changed" => ("Synced folder changed", "Icon.Status.Error", "Brush.Negative"),
            "storage_ambiguous" => ("Can't identify the sync drive", "Icon.Status.Error", "Brush.Negative"),
            "unreadable" => ("Can't access the synced folder", "Icon.Status.Error", "Brush.Negative"),
            "unwatchable" => ("Can't watch all folders", "Icon.Status.Error", "Brush.Negative"),
            _ => ("Sync failed", "Icon.Status.Error", "Brush.Negative"),
        };

        // A paused folder's reason is its end time, already in the state line; any other reason is the service's own account,
        // a pending folder's included, since it says what the folder waits for. Failing items come before it, and the
        // items not synchronised fill the line only when nothing else does.
        var coverage = status["coverage"] is JsonArray gaps ? gaps.Count : 0;
        Detail = state switch
        {
            "paused" or "up_to_date" => null,
            "pending" when failures > 0 => Failed(failures),
            _ => reason,
        };
        Detail ??= coverage switch
        {
            0 => null,
            1 => "1 item isn't synced. See Activity",
            _ => $"{coverage} items aren't synced. See Activity",
        };
    }

    private static string Failed(int count) => count == 1 ? "1 item couldn't sync" : $"{count} items couldn't sync";

    /// <summary>"Paused", with the Windows client's "(until …)" where the pause ends at a time.</summary>
    private static string Paused(string? reason, TimeZoneInfo zone)
    {
        const string Prefix = "Paused until ";
        if (reason is null || !reason.StartsWith(Prefix, StringComparison.Ordinal)
            || !DateTimeOffset.TryParse(reason[Prefix.Length..], CultureInfo.InvariantCulture, DateTimeStyles.None, out var until))
        {
            return "Paused";
        }

        var local = TimeZoneInfo.ConvertTime(until, zone);
        return $"Paused (until {local.ToString("d MMM HH:mm", CultureInfo.InvariantCulture)})";
    }
}

/// <summary>One pause a folder's menu offers: its label and the command that sends it.</summary>
public sealed record FolderPause(string Label, IAsyncRelayCommand Command);

/// <summary>What a folder's menu does, carried out by My computer through the socket and the desktop.</summary>
public interface IFolderActions
{
    void Open(FolderViewModel folder);

    Task PauseAsync(FolderViewModel folder, PauseChoice choice);

    Task ResumeAsync(FolderViewModel folder);

    Task RemoveAsync(FolderViewModel folder);
}
