using CommunityToolkit.Mvvm.ComponentModel;

namespace DriveLinux.App.Tray;

/// <summary>
/// Whether the desktop can show a tray icon: the session bus's status-notifier watcher, asked at start and asked
/// again at each of its announcements of a host arriving or leaving. The tray exists only while this says a host is
/// registered, so the app never runs unseen on a desktop that cannot reach it.
/// </summary>
public sealed partial class TrayHost(ITrayBus bus) : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private IDisposable? _watch;

    [ObservableProperty]
    private bool _hasHost;

    /// <summary>Asks the watcher now, then keeps asking at each announcement for as long as the app runs.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _watch = await bus.WatchHostChangesAsync(AskAgain, cancellationToken).ConfigureAwait(false);
        await AskAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The watcher announced a host arriving or leaving, so the answer held is stale.</summary>
    private void AskAgain() => _ = AskAsync(_stopping.Token);

    private async Task AskAsync(CancellationToken cancellationToken) =>
        HasHost = await bus.IsHostRegisteredAsync(cancellationToken).ConfigureAwait(false);

    public void Dispose()
    {
        _stopping.Cancel();
        _watch?.Dispose();
        _watch = null;
    }
}
