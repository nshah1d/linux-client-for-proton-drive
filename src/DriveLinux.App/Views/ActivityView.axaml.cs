using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using DriveLinux.App.ViewModels;

namespace DriveLinux.App.Views;

public sealed partial class ActivityView : UserControl
{
    public ActivityView()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>Exports a recovery entry to the folder the person chooses; choosing none changes nothing.</summary>
    private async void OnExportRecovery(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecoveryRow row } && DataContext is ActivityViewModel page && await ChooseFolderAsync() is { } path)
        {
            await page.ExportAsync(row, path);
        }
    }

    /// <summary>Exports a conflict's kept bytes to the folder the person chooses; choosing none changes nothing.</summary>
    private async void OnExportConflict(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ConflictRow row } && DataContext is ActivityViewModel page && await ChooseFolderAsync() is { } path)
        {
            await page.ExportAsync(row, path);
        }
    }

    /// <summary>The local folder the desktop's folder chooser returns, or null where the desktop has no chooser or none is chosen.</summary>
    private async Task<string?> ChooseFolderAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return null;
        }

        var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Export kept copy", AllowMultiple = false });
        return chosen is [{ } folder] ? folder.TryGetLocalPath() : null;
    }
}
