using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using DriveLinux.App.Desktop;
using DriveLinux.App.Service;
using DriveLinux.App.Theme;
using DriveLinux.App.Tray;
using DriveLinux.App.ViewModels;
using DriveLinux.App.Views;

namespace DriveLinux.App;

/// <summary>The app: Fluent controls, Proton's and Fluent's drawings, and the two palettes, following the desktop's preference.</summary>
public sealed class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources.ThemeDictionaries[ThemeVariant.Dark] = Brushes(Palette.Dark);
        Resources.ThemeDictionaries[ThemeVariant.Light] = Brushes(Palette.Light);
        if (Styles.OfType<FluentTheme>().FirstOrDefault() is { } fluent)
        {
            fluent.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Palette.Dark.Accent };
            fluent.Palettes[ThemeVariant.Light] = new ColorPaletteResources { Accent = Palette.Light.Accent };
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var model = new MainViewModel(new ServiceClient(ServiceClient.InstalledSocket));
            var window = new MainWindow { DataContext = model, Icon = TrayDrawing.Draw(TrayIconState.Active) };
            desktop.MainWindow = window;
            StartRefreshing(model);
            StartTray(model, window, desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Makes the tray only where the session bus hosts one status-notifier area, and keeps it while it does. Where
    /// none hosts one the window's close exits the app, because nothing else could reach it.
    /// </summary>
    private static void StartTray(MainViewModel model, Window window, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var host = new TrayHost(new SessionBus());
        var menu = new TrayMenuViewModel(model, new DesktopActions(), window.Show, () => desktop.Shutdown());
        var wiring = new TrayWiring(model, host, menu, new ApplicationTrayIcons());
        wiring.Attach(window);
        desktop.Exit += (_, _) =>
        {
            wiring.Dispose();
            host.Dispose();
        };

        // A check that fails leaves the app trayless, as with no host, and says why on standard error.
        _ = host.StartAsync(CancellationToken.None).ContinueWith(
            started => Console.Error.WriteLine($"The tray's host check failed: {started.Exception?.GetBaseException()}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>How often the window reads the service's status, which is the service's own and crosses no network.</summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Reads the service at once and then at the refresh interval for as long as the app runs. A read still under way when
    /// the next is due is not overlapped, so a slow answer never queues reads behind it.
    /// </summary>
    private static void StartRefreshing(MainViewModel model)
    {
        var reading = false;
        async void Refresh(object? sender, EventArgs e)
        {
            if (reading)
            {
                return;
            }

            reading = true;
            try
            {
                await model.RefreshAsync(CancellationToken.None);
            }
            finally
            {
                reading = false;
            }
        }

        new DispatcherTimer(RefreshInterval, DispatcherPriority.Background, Refresh).Start();
        Refresh(null, EventArgs.Empty);
    }

    /// <summary>One appearance's colours as the brushes the views name.</summary>
    internal static ResourceDictionary Brushes(Palette palette) => new()
    {
        ["Brush.Ground"] = new SolidColorBrush(palette.Ground),
        ["Brush.Surface"] = new SolidColorBrush(palette.Surface),
        ["Brush.Separator"] = new SolidColorBrush(palette.Separator),
        ["Brush.Selection"] = new SolidColorBrush(palette.Selection),
        ["Brush.Text"] = new SolidColorBrush(palette.Text),
        ["Brush.SecondaryText"] = new SolidColorBrush(palette.SecondaryText),
        ["Brush.Primary"] = new SolidColorBrush(palette.Primary),
        ["Brush.Positive"] = new SolidColorBrush(palette.Positive),
        ["Brush.Warning"] = new SolidColorBrush(palette.Warning),
        ["Brush.Negative"] = new SolidColorBrush(palette.Negative),
    };
}
