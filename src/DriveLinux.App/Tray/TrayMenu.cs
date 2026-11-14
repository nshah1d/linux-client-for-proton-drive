using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DriveLinux.App.Desktop;
using DriveLinux.App.ViewModels;

namespace DriveLinux.App.Tray;

/// <summary>
/// The tray menu's state: the Windows client's items over this app's model. Sign in is offered only while nobody is
/// signed in, the folders are the roots My computer holds, one entry for a single root and one per root otherwise,
/// and the pause and the resume reach every root at once, as Activity's do. Exit's label states what it leaves
/// running, because the service runs as its own unit.
/// </summary>
public sealed partial class TrayMenuViewModel(MainViewModel model, IDesktopActions desktop, Action showApp, Action exit) : ObservableObject
{
    /// <summary>The Windows client's own address of Proton Drive on the web.</summary>
    public static readonly Uri DriveWeb = new("https://drive.proton.me");

    /// <summary>The one root's entry, the Windows client's own label for it.</summary>
    public const string SingleFolderLabel = "Open local folder";

    /// <summary>Exit's label, which states that the service keeps running.</summary>
    public const string ExitLabel = "Quit app (sync keeps running)";

    [ObservableProperty]
    private bool _signedOut;

    [ObservableProperty]
    private bool _everyRootPaused;

    [ObservableProperty]
    private bool _showPause;

    public ObservableCollection<TrayFolder> Folders { get; } = [];

    /// <summary>Sign in opens the desktop's terminal on the launcher's sign-in, exactly as the Account page's does.</summary>
    public IRelayCommand SignInCommand => model.Account.SignInCommand;

    /// <summary>The Windows client's pauses, each pausing every folder with its end.</summary>
    public IReadOnlyList<FolderPause> PauseOptions =>
        [.. PauseChoice.All.Select(choice => new FolderPause(choice.Label, new AsyncRelayCommand(() => model.Activity.PauseAsync(choice))))];

    /// <summary>Resume returns every folder to synchronising at once.</summary>
    public IAsyncRelayCommand ResumeSyncCommand => model.Activity.ResumeCommand;

    [RelayCommand]
    private void OpenInBrowser() => desktop.OpenAddress(DriveWeb);

    [RelayCommand]
    private void ShowApp() => showApp();

    [RelayCommand]
    private void Exit() => exit();

    /// <summary>Reads the model's current state into the menu: whether anybody is signed in, the folders, and whether every root is paused.</summary>
    public void Update()
    {
        SignedOut = !model.Account.SignedIn;
        EveryRootPaused = model.Activity.EveryRootPaused;
        ShowPause = model.Activity.ShowPauseButton && model.MyComputer.Folders.Count > 0;
        var folders = model.MyComputer.Folders;
        var single = folders.Count == 1;
        Folders.Clear();
        foreach (var folder in folders)
        {
            var path = folder.Path;
            Folders.Add(new TrayFolder(single ? SingleFolderLabel : folder.Name, path, new RelayCommand(() => desktop.OpenFolder(path))));
        }
    }
}

/// <summary>One folder entry of the tray menu: its label and the command that opens its path in the file manager.</summary>
public sealed record TrayFolder(string Label, string Path, IRelayCommand OpenCommand);
