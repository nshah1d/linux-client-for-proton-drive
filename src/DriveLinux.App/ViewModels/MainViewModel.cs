using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using DriveLinux.App.Desktop;
using DriveLinux.App.Service;
using DriveLinux.App.Status;

namespace DriveLinux.App.ViewModels;

/// <summary>The app's pages, in the Windows client's order, less Photos, which this client has no part in.</summary>
public enum AppPage
{
    Activity,
    MyComputer,
    SharedWithMe,
    Settings,
    Account,
    About,
}

/// <summary>One entry of the sidebar: its page, its label, the key of the drawing beside it, and its badge of what needs attention.</summary>
public sealed partial class NavigationItem(AppPage page, string label, string iconKey) : ObservableObject
{
    public AppPage Page { get; } = page;

    public string Label { get; } = label;

    public string IconKey { get; } = iconKey;

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>What the entry counts for its page, as the Activity entry counts failures and conflicts.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge))]
    private int _badge;

    public bool HasBadge => Badge > 0;
}

/// <summary>
/// The main window's state: the sidebar, the page shown, the app's one status and the account's storage, all read from
/// the service through the socket, and the one dialog drawn over the window while it waits for an answer.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDialogs
{
    private readonly IServiceClient _service;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;
    private DateTimeOffset? _accountReadAt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusIconKey), nameof(StatusBrushKey), nameof(StatusDetail))]
    private AppStatus _status = new(AppDisplayStatus.ServiceUnavailable, null, null);

    [ObservableProperty]
    private string _storageText = "Storage info unavailable";

    [ObservableProperty]
    private double _storageFraction;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentPage))]
    private NavigationItem _current;

    [ObservableProperty]
    private DialogViewModel? _dialog;

    /// <summary>The line beneath the status while the service is still working on a request from this app, or nothing.</summary>
    [ObservableProperty]
    private string? _workingDetail;

    private readonly List<string> _working = [];

    public MainViewModel(IServiceClient service)
        : this(service, new DesktopActions(), TimeProvider.System, TimeZoneInfo.Local)
    {
    }

    public MainViewModel(IServiceClient service, IDesktopActions desktop, TimeProvider time, TimeZoneInfo zone, IAutostart? autostart = null)
    {
        service = new NamedAnswers(new FollowedAnswers(service, time, Working));
        _service = service;
        _time = time;
        _zone = zone;
        Settings = new SettingsViewModel(service, this, desktop, autostart ?? XdgAutostart.ForThisUser());
        Account = new AccountViewModel(service, this, desktop);
        About = new AboutViewModel(service, desktop);
        SharedWithMe = new SharedWithMeViewModel(service, AddShareAsync);
        MyComputer = new MyComputerViewModel(service, this, desktop, time, zone);
        Activity = new ActivityViewModel(service, this, time, zone);
        Navigation =
        [
            new(AppPage.Activity, "Activity", "Icon.NavigationMenu.Activity"),
            new(AppPage.MyComputer, "My computer", "Icon.NavigationMenu.MyComputer"),
            new(AppPage.SharedWithMe, "Shared with me", "Icon.NavigationMenu.Users"),
            new(AppPage.Settings, "Settings", "Icon.NavigationMenu.Settings"),
            new(AppPage.Account, "Account", "Icon.NavigationMenu.Account"),
            new(AppPage.About, "About", "Icon.InfoCircle"),
        ];
        _current = Navigation[0];
        _current.IsSelected = true;
        foreach (var item in Navigation)
        {
            item.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(NavigationItem.IsSelected) && item.IsSelected)
                {
                    // One page is chosen at a time in the model itself, not only through the window's radio group, so a
                    // page chosen from code, as Shared with me chooses My computer, leaves no other entry marked.
                    foreach (var other in Navigation.Where(other => other != item && other.IsSelected))
                    {
                        other.IsSelected = false;
                    }

                    Current = item;
                }
            };
        }
    }

    public ObservableCollection<NavigationItem> Navigation { get; }

    public MyComputerViewModel MyComputer { get; }

    public ActivityViewModel Activity { get; }

    public SharedWithMeViewModel SharedWithMe { get; }

    public SettingsViewModel Settings { get; }

    public AccountViewModel Account { get; }

    public AboutViewModel About { get; }

    /// <summary>
    /// How often the account is read from Proton for the sidebar's storage. The status the window refreshes from is the
    /// service's own and costs nothing on the network; the account is a request to Proton, so it is read at the first
    /// answer and then at this interval, never on the status cadence.
    /// </summary>
    internal static readonly TimeSpan AccountInterval = TimeSpan.FromMinutes(10);

    /// <summary>The page drawn beside the sidebar, or null for a page that shows its title alone.</summary>
    public object? CurrentPage => Current.Page switch
    {
        AppPage.Activity => Activity,
        AppPage.MyComputer => MyComputer,
        AppPage.SharedWithMe => SharedWithMe,
        AppPage.Settings => Settings,
        AppPage.Account => Account,
        AppPage.About => About,
        _ => null,
    };

    /// <summary>Shared with me reads the shares from Proton, Settings the service's limits, About its version and Account the account, each time it is shown.</summary>
    partial void OnCurrentChanged(NavigationItem value)
    {
        Func<Task>? refresh = value.Page switch
        {
            AppPage.SharedWithMe => () => SharedWithMe.RefreshAsync(CancellationToken.None),
            AppPage.Settings => () => Settings.RefreshAsync(CancellationToken.None),
            AppPage.Account => () => Account.RefreshAsync(CancellationToken.None),
            AppPage.About => () => About.RefreshAsync(CancellationToken.None),
            _ => null,
        };
        if (refresh is not null)
        {
            _ = RefreshPageAsync(value.Page, refresh);
        }
    }

    /// <summary>
    /// Reads a page from the service within the same boundary as the status refresh: an answer the page cannot read is
    /// shown as the app's status names it, with the field it failed on, and on Shared with me as the page's own failure
    /// line, rather than leaving the page unloaded in a task nobody observes.
    /// </summary>
    internal async Task RefreshPageAsync(AppPage page, Func<Task> refresh)
    {
        try
        {
            await refresh().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ShowUnreadable(exception.Message);
            if (page == AppPage.SharedWithMe)
            {
                SharedWithMe.Failure = exception.Message;
            }
        }
    }

    /// <summary>Moves to My computer and starts adding the chosen local folder with the share already chosen.</summary>
    private Task AddShareAsync(string localPath, string shareName)
    {
        Navigation.Single(item => item.Page == AppPage.MyComputer).IsSelected = true;
        return MyComputer.BeginAddAsync(localPath, shareName);
    }

    public async Task<bool> ConfirmAsync(string title, IReadOnlyList<string> lines, string confirm) => await AskAsync(new DialogViewModel(title, lines, confirm)).ConfigureAwait(true);

    public Task InformAsync(string title, IReadOnlyList<string> lines) => AskAsync(new DialogViewModel(title, lines, null));

    /// <summary>Shows one dialog until it is answered; a dialog already open is answered as cancelled first.</summary>
    private async Task<bool> AskAsync(DialogViewModel dialog)
    {
        Dialog?.DismissCommand.Execute(null);
        Dialog = dialog;
        try
        {
            return await dialog.Answer.ConfigureAwait(true);
        }
        finally
        {
            if (Dialog == dialog)
            {
                Dialog = null;
            }
        }
    }

    public string StatusIconKey => Status.IconKey;

    public string StatusBrushKey => Status.BrushKey;

    /// <summary>The line beneath the status while synchronising: when the folders still working last synced, or nothing.</summary>
    public string? StatusDetail => Status.LastSynced(_time, _zone);

    /// <summary>How the working line names what the service is still doing for an operation this app sent.</summary>
    internal static string WorkingOn(string operation) => operation switch
    {
        "add_root" => "Adding a folder",
        "remove_root" => "Removing a folder",
        "pause" => "Pausing sync",
        "resume" => "Resuming sync",
        "reconcile" => "Checking the folder again",
        "export_recovery" => "Exporting a kept copy",
        "discard_recovery" => "Discarding a kept copy",
        "resolve_conflict" => "Resolving a conflict",
        "set_bandwidth" => "Saving limits",
        "sign_out" => "Signing out",
        _ => "Finishing a request",
    };

    /// <summary>Keeps the working line naming the latest request the service is still working on, and clears it when none is left.</summary>
    private void Working(string operation, bool started)
    {
        if (started)
        {
            _working.Add(operation);
        }
        else
        {
            _working.Remove(operation);
        }

        WorkingDetail = _working.Count == 0 ? null : WorkingOn(_working[^1]);
    }

    /// <summary>
    /// Reads the roots' status, the session and the account's storage from the service and updates what the window shows.
    /// The session is read apart from the roots, which cannot report a session that ended while no folder runs. An answer
    /// this app cannot read is shown as such: the refresh runs on a timer whose fault would otherwise end the app, and the
    /// same answer would end it again at every tick.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshFromServiceAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ShowUnreadable(exception.Message);
        }
    }

    /// <summary>Shows an answer the app could not read as its status, in Activity and on its badge, with no storage beneath it.</summary>
    private void ShowUnreadable(string what)
    {
        Status = AppStatus.Unreadable(what);
        Account.Update(Status);
        Activity.ShowUnreadable(Status);
        Navigation.Single(item => item.Page == AppPage.Activity).Badge = Activity.Attention;
        ShowStorage(null);
    }

    private async Task RefreshFromServiceAsync(CancellationToken cancellationToken)
    {
        var status = await _service.SendAsync("status", null, null, cancellationToken).ConfigureAwait(true);
        var roots = status is { Completed: true } ? status.Result as JsonArray : null;
        var session = roots is null ? null : await _service.SendAsync("session", null, null, cancellationToken).ConfigureAwait(true);
        Status = AppStatus.From(roots, session is { Completed: true } ? session.Result as JsonObject : null, roots is not null || _service.SessionStored);
        MyComputer.Update(roots);
        var wasSignedIn = Account.SignedIn;
        Account.Update(Status);
        if (!wasSignedIn && Account.SignedIn && ReferenceEquals(CurrentPage, Account))
        {
            _ = Account.RefreshAsync(cancellationToken);
        }

        await Activity.UpdateAsync(roots, Status, cancellationToken).ConfigureAwait(true);
        Navigation.Single(item => item.Page == AppPage.Activity).Badge = Activity.Attention;

        // Storage belongs to the signed-in account: with no session, or no service answering, none is shown.
        if (!Account.SignedIn)
        {
            _accountReadAt = null;
            ShowStorage(null);
            return;
        }

        var now = _time.GetUtcNow();
        if (_accountReadAt is { } last && now - last < AccountInterval)
        {
            return;
        }

        _accountReadAt = now;
        ShowStorage(await _service.SendAsync("account", null, null, cancellationToken).ConfigureAwait(true));
    }

    /// <summary>The sidebar's storage from an account answer, or that it is not available.</summary>
    private void ShowStorage(ServiceAnswer? account)
    {
        if (account is { Completed: true, Result: JsonObject summary }
            && summary.Whole("used_bytes") is { } used && summary.Whole("max_bytes") is { } max && max > 0)
        {
            StorageFraction = Math.Clamp((double)used / max, 0, 1);
            StorageText = $"{Sizes.Format(used)} of {Sizes.Format(max)} used";
        }
        else
        {
            StorageFraction = 0;
            StorageText = "Storage info unavailable";
        }
    }
}

/// <summary>Byte counts in binary units, to two decimal places below ten and one above.</summary>
public static class Sizes
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(long bytes)
    {
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value.ToString(value < 10 ? "0.##" : "0.#", System.Globalization.CultureInfo.InvariantCulture)} {Units[unit]}";
    }
}
