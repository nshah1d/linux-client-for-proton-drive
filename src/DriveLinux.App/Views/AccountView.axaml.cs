using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace DriveLinux.App.Views;

public sealed partial class AccountView : UserControl
{
    public AccountView()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
