using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using DriveLinux.App.ViewModels;

namespace DriveLinux.App.Views;

public sealed partial class MyComputerView : UserControl
{
    public MyComputerView()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>Asks the desktop's folder chooser for one local folder, then starts adding it; choosing none changes nothing.</summary>
    private async void OnAddFolders(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MyComputerViewModel page || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Add folder", AllowMultiple = false });
        if (chosen is [{ } folder] && folder.TryGetLocalPath() is { } path)
        {
            await page.BeginAddAsync(path);
        }
    }
}
