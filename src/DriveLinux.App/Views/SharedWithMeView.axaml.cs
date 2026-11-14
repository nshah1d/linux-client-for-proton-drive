using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using DriveLinux.App.ViewModels;

namespace DriveLinux.App.Views;

public sealed partial class SharedWithMeView : UserControl
{
    public SharedWithMeView()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>Asks the desktop's folder chooser where the share syncs to, then starts adding it; choosing none changes nothing.</summary>
    private async void OnSync(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SharedWithMeViewModel page || (sender as Control)?.DataContext is not SharedChoice share
            || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"Sync \"{share.Name}\" to", AllowMultiple = false });
        if (chosen is [{ } folder] && folder.TryGetLocalPath() is { } path)
        {
            await page.SyncAsync(share, path);
        }
    }
}
