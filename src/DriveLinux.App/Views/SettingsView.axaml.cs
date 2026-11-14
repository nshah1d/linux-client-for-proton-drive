using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace DriveLinux.App.Views;

public sealed partial class SettingsView : UserControl
{
    public SettingsView()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
