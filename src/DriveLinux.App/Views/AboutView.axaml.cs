using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace DriveLinux.App.Views;

public sealed partial class AboutView : UserControl
{
    public AboutView()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
