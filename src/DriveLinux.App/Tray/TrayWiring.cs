using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DriveLinux.App.Status;
using DriveLinux.App.ViewModels;

namespace DriveLinux.App.Tray;

/// <summary>The platform step of the tray: showing and removing the icon, apart so the wiring's tests observe the step instead of touching a desktop.</summary>
public interface ITrayIcons
{
    /// <summary>Shows the tray icon from now on.</summary>
    void Show(TrayIcon icon);

    /// <summary>Removes the tray icon.</summary>
    void Remove(TrayIcon icon);
}

/// <summary>Applies the tray icon through the running application, which owns the tray icons a desktop shows.</summary>
public sealed class ApplicationTrayIcons : ITrayIcons
{
    public void Show(TrayIcon icon) => TrayIcon.SetIcons(Application.Current!, new TrayIcons { icon });

    public void Remove(TrayIcon icon)
    {
        icon.Dispose();
        if (Application.Current is { } app)
        {
            TrayIcon.SetIcons(app, null);
        }
    }
}

/// <summary>
/// Holds the tray together: where the desktop hosts one, it makes the icon, draws the app's status on it and keeps
/// its menu current, and closing the window hides the app into the tray; where none hosts one, no icon is made and
/// closing the window exits. A host that leaves removes the icon and shows the window again, so the app is never
/// stranded where nobody can reach it.
/// </summary>
public sealed class TrayWiring : IDisposable
{
    private readonly MainViewModel _model;
    private readonly TrayHost _host;
    private readonly TrayMenuViewModel _menu;
    private readonly ITrayIcons _icons;
    private readonly Func<TrayIconState, WindowIcon?> _drawIcon;
    private readonly NotifyCollectionChangedEventHandler _foldersChanged;
    private Window? _window;
    private TrayIcon? _icon;

    public TrayWiring(MainViewModel model, TrayHost host, TrayMenuViewModel menu, ITrayIcons icons, Func<TrayIconState, WindowIcon?>? drawIcon = null)
    {
        _model = model;
        _host = host;
        _menu = menu;
        _icons = icons;
        _drawIcon = drawIcon ?? TrayDrawing.Draw;
        _foldersChanged = (_, _) => OnUi(RebuildMenu);
    }

    /// <summary>The state the icon was last drawn in, folded from the app's one status.</summary>
    public TrayIconState IconState { get; private set; }

    /// <summary>The tray is made only where the desktop hosts one.</summary>
    private bool ShouldMakeTray => _host.HasHost;

    /// <summary>Attaches to the window the tray hides and shows, and makes or removes the icon as the host stands now.</summary>
    public void Attach(Window window)
    {
        _window = window;
        window.Closing += OnWindowClosing;
        _host.PropertyChanged += OnHostChanged;
        _model.PropertyChanged += OnModelChanged;
        _model.MyComputer.Folders.CollectionChanged += _foldersChanged;
        _model.Activity.PropertyChanged += OnActivityChanged;
        _model.Account.PropertyChanged += OnAccountChanged;
        Apply();
    }

    public void Dispose()
    {
        if (_window is { } window)
        {
            window.Closing -= OnWindowClosing;
        }

        _host.PropertyChanged -= OnHostChanged;
        _model.PropertyChanged -= OnModelChanged;
        _model.MyComputer.Folders.CollectionChanged -= _foldersChanged;
        _model.Activity.PropertyChanged -= OnActivityChanged;
        _model.Account.PropertyChanged -= OnAccountChanged;
        RemoveIcon();
    }

    /// <summary>
    /// Hides the window only when the person closes it while the icon is shown. Exit, the session ending and a host
    /// whose icon is not yet made all let the close through, so the app neither blocks a logout nor hides with no way back.
    /// </summary>
    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_icon is null || e.CloseReason != WindowCloseReason.WindowClosing)
        {
            return;
        }

        // The app stays within reach in the tray: hiding the window keeps it running where the person can still open it.
        e.Cancel = true;
        _window?.Hide();
    }

    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TrayHost.HasHost))
        {
            return;
        }

        OnUi(() =>
        {
            Apply();
            if (!_host.HasHost && _window is { } window)
            {
                // A host that leaves must not strand a hidden app: the window comes back.
                window.Show();
            }
        });
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.Status))
        {
            return;
        }

        OnUi(() =>
        {
            RebuildMenu();
            Redraw();
        });
    }

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ActivityViewModel.EveryRootPaused) or nameof(ActivityViewModel.ShowPauseButton))
        {
            OnUi(RebuildMenu);
        }
    }

    private void OnAccountChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountViewModel.SignedIn))
        {
            OnUi(RebuildMenu);
        }
    }

    private void Apply()
    {
        if (ShouldMakeTray && _icon is null && _window is not null)
        {
            _menu.Update();
            _icon = new TrayIcon
            {
                ToolTipText = "Linux Client for Proton Drive",
                Menu = MenuOf(),
                Command = _menu.ShowAppCommand,
            };
            Redraw();
            _icons.Show(_icon);
        }
        else if (!ShouldMakeTray)
        {
            RemoveIcon();
        }
    }

    private void RebuildMenu()
    {
        if (_icon is null)
        {
            return;
        }

        _menu.Update();
        _icon.Menu = MenuOf();
    }

    private void Redraw()
    {
        IconState = TrayIconStates.From(_model.Status.Display);
        if (_icon is { } icon && _drawIcon(IconState) is { } drawn)
        {
            icon.Icon = drawn;
        }
    }

    private void RemoveIcon()
    {
        if (_icon is not { } icon)
        {
            return;
        }

        _icons.Remove(icon);
        _icon = null;
    }

    /// <summary>The Windows client's menu over this app's model: sign in, the folders, the web, the app, the pauses, the resume and an exit that names what it leaves running.</summary>
    private NativeMenu MenuOf()
    {
        var menu = new NativeMenu();
        menu.Items.Add(new NativeMenuItem("Sign in") { Command = _menu.SignInCommand, IsVisible = _menu.SignedOut });
        foreach (var folder in _menu.Folders)
        {
            menu.Items.Add(new NativeMenuItem(folder.Label) { Command = folder.OpenCommand });
        }

        menu.Items.Add(new NativeMenuItem("Open Proton Drive in browser") { Command = _menu.OpenInBrowserCommand });
        menu.Items.Add(new NativeMenuItem("Open Linux Client for Proton Drive") { Command = _menu.ShowAppCommand });

        var pause = new NativeMenuItem("Pause sync") { IsVisible = _menu.ShowPause };
        var pauses = new NativeMenu();
        foreach (var option in _menu.PauseOptions)
        {
            pauses.Items.Add(new NativeMenuItem(option.Label) { Command = option.Command });
        }

        pause.Menu = pauses;
        menu.Items.Add(pause);
        menu.Items.Add(new NativeMenuItem("Resume sync") { Command = _menu.ResumeSyncCommand, IsVisible = _menu.EveryRootPaused });
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(new NativeMenuItem(TrayMenuViewModel.ExitLabel) { Command = _menu.ExitCommand });
        return menu;
    }

    /// <summary>Runs on the interface's thread, because the tray icon and the window belong to it.</summary>
    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }
}

/// <summary>
/// The tray's states, as Proton's Windows client draws its own: the app's mark in purple while it works and in grey
/// while it does not, with a badge naming the state. Active is the mark alone, the app's window icon; signed out is the
/// grey mark alone.
/// </summary>
public enum TrayIconState
{
    Active,
    Inactive,
    Synchronized,
    Synchronizing,
    Warning,
    Paused,
    Offline,
    Error,
}

/// <summary>The tray's state for the app's one status, so the tray never shows anything the sidebar does not.</summary>
public static class TrayIconStates
{
    public static TrayIconState From(AppDisplayStatus display) => display switch
    {
        AppDisplayStatus.Synchronized => TrayIconState.Synchronized,
        AppDisplayStatus.Synchronizing => TrayIconState.Synchronizing,
        AppDisplayStatus.SynchronizationWarning => TrayIconState.Warning,
        AppDisplayStatus.SynchronizationPaused => TrayIconState.Paused,
        AppDisplayStatus.Offline => TrayIconState.Offline,
        AppDisplayStatus.SignedOut => TrayIconState.Inactive,
        AppDisplayStatus.NoFolders => TrayIconState.Active,
        _ => TrayIconState.Error,
    };
}

/// <summary>
/// Draws the app's mark, Fluent's filled folder, at 64 pixels with the state's badge on a white disc at its corner, as
/// Proton's tray icons are drawn. The colours are fixed rather than themed, because the panel behind the icon is the
/// desktop's, not the app's.
/// </summary>
public static class TrayDrawing
{
    private const int Size = 64;
    private static readonly Point BadgeCentre = new(46.5, 46.5);
    private static readonly Color Working = Color.Parse("#6D4AFF");
    private static readonly Color Stopped = Color.Parse("#8A8796");

    /// <summary>The mark in the given state as an icon, or null where the drawings are missing.</summary>
    public static WindowIcon? Draw(TrayIconState state)
    {
        using var bitmap = Render(state);
        return bitmap is null ? null : new WindowIcon(bitmap);
    }

    /// <summary>The mark in the given state as a 64-pixel bitmap, or null where the drawings are missing.</summary>
    public static RenderTargetBitmap? Render(TrayIconState state)
    {
        if (Application.Current is not { } app || Drawing(app, "Icon.Fluent.FolderFilled") is not { } folder)
        {
            return null;
        }

        var working = state is TrayIconState.Active or TrayIconState.Synchronized or TrayIconState.Synchronizing or TrayIconState.Warning;
        var bitmap = new RenderTargetBitmap(new PixelSize(Size, Size));
        using (var context = bitmap.CreateDrawingContext())
        {
            Fill(context, folder, working ? Working : Stopped, 3.1, -2, -4);
            if (Badge(state) is { } badge && Drawing(app, badge.Key) is { } glyph)
            {
                context.DrawEllipse(Brushes.White, null, BadgeCentre, 17, 17);
                if (badge.CutOut)
                {
                    // A filled disc drawing carries its glyph as a cut-out, so the white beneath shows through it.
                    Fill(context, glyph, badge.Colour, 1.65, 30, 30);
                }
                else
                {
                    context.DrawEllipse(new SolidColorBrush(badge.Colour), null, BadgeCentre, 15, 15);
                    Fill(context, glyph, Colors.White, 1.2, 34.5, 34.5);
                }
            }
        }

        return bitmap;
    }

    /// <summary>Each state's badge: its drawing, its colour, and whether the drawing is a disc with its glyph cut out.</summary>
    private static (string Key, Color Colour, bool CutOut)? Badge(TrayIconState state) => state switch
    {
        TrayIconState.Synchronized => ("Icon.Status.Synchronized", Color.Parse("#1EA885"), true),
        TrayIconState.Synchronizing => ("Icon.Status.Synchronizing", Color.Parse("#1AA7FF"), true),
        TrayIconState.Warning => ("Icon.Status.Warning", Color.Parse("#E5A800"), false),
        TrayIconState.Paused => ("Icon.Fluent.Pause", Color.Parse("#4A4658"), false),
        TrayIconState.Offline => ("Icon.Status.Offline", Color.Parse("#4A4658"), false),
        TrayIconState.Error => ("Icon.Status.Error", Color.Parse("#F5385A"), true),
        _ => null,
    };

    private static StreamGeometry? Drawing(Application app, string key) =>
        app.TryGetResource(key, app.ActualThemeVariant, out var resource) ? resource as StreamGeometry : null;

    /// <summary>Fills a 20-unit drawing scaled and moved onto the 64-pixel icon.</summary>
    private static void Fill(DrawingContext context, Geometry drawing, Color colour, double scale, double x, double y)
    {
        using var transform = context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(x, y));
        context.DrawGeometry(new SolidColorBrush(colour), null, drawing);
    }
}
