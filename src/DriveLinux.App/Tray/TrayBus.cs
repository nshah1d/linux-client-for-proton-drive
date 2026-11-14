using System.Net.Sockets;
using Tmds.DBus.Protocol;

namespace DriveLinux.App.Tray;

/// <summary>
/// The session bus as the tray needs it: whether the desktop hosts a status-notifier area, and the watcher's own
/// announcements of a host arriving or leaving. Everything the tray decides comes through this, so the tray's tests
/// answer from a stand-in and never touch a real bus.
/// </summary>
public interface ITrayBus
{
    /// <summary>
    /// Asks the status-notifier watcher whether a host is registered. A bus that cannot be reached, a watcher that
    /// does not answer and any answer that cannot be read all mean no host.
    /// </summary>
    Task<bool> IsHostRegisteredAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Watches the watcher's signals of a host registering and unregistering; each signal reaches the given action
    /// once. Returns null where the bus cannot be reached, leaving the tray to the last answer it holds.
    /// </summary>
    Task<IDisposable?> WatchHostChangesAsync(Action changed, CancellationToken cancellationToken);
}

/// <summary>
/// The session bus itself, spoken through the library the app's own desktop integration ships with. One connection
/// is made for the app's life; where the session bus is absent, as on a headless or SSH session, every answer is no
/// host and no watch, and the tray is never made.
/// </summary>
public sealed class SessionBus : ITrayBus, IDisposable
{
    private const string Watcher = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";

    private DBusConnection? _connection;
    private bool _connectionFailed;

    public async Task<bool> IsHostRegisteredAsync(CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            return false;
        }

        try
        {
            return await connection.CallMethodAsync(HostQuestion(connection), static (reply, _) => reply.GetBodyReader().ReadVariantValue().GetBool(), null).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is DBusExceptionBase or DBusConnectFailedException or ObjectDisposedException or OperationCanceledException or IOException or SocketException)
        {
            // The check must never fail the app: a watcher that does not answer this way is one that hosts nothing.
            return false;
        }
    }

    public async Task<IDisposable?> WatchHostChangesAsync(Action changed, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            return null;
        }

        try
        {
            var watches = new List<IDisposable>();
            Action<Notification> onSignal = notification =>
            {
                // A completion notice is the watcher leaving the bus, not a host changing; only a signal re-asks.
                if (notification.Type == NotificationType.Value)
                {
                    changed();
                }
            };

            foreach (var signal in (string[])["StatusNotifierHostRegistered", "StatusNotifierHostUnregistered"])
            {
                watches.Add(await connection.WatchSignalAsync(Watcher, WatcherPath, Watcher, signal, onSignal, ObserverFlags.None, emitOnCapturedContext: false, state: null).ConfigureAwait(false));
            }

            // A watcher that leaves the bus, as when the desktop's status-icon extension is turned off or its shell
            // restarts, sends neither signal above; the bus's own announcement of the watcher's name changing owner does.
            var ownerChanged = new MatchRule
            {
                Type = MessageType.Signal,
                Sender = "org.freedesktop.DBus",
                Path = "/org/freedesktop/DBus",
                Interface = "org.freedesktop.DBus",
                Member = "NameOwnerChanged",
                Arg0 = Watcher,
            };
            Action<Notification<bool>> onOwner = notification =>
            {
                if (notification.HasValue)
                {
                    changed();
                }
            };
            watches.Add(await connection.AddMatchAsync(ownerChanged, static (_, _) => true, onOwner, emitOnCapturedContext: false).ConfigureAwait(false));

            return new Watch(() =>
            {
                foreach (var watch in watches)
                {
                    watch.Dispose();
                }
            });
        }
        catch (Exception exception) when (exception is DBusExceptionBase or DBusConnectFailedException or ObjectDisposedException or OperationCanceledException or IOException or SocketException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }

    /// <summary>
    /// The watcher's <c>Properties.Get</c> for whether a host is registered. The writer is disposed in the same method
    /// that creates the message, so the message alone crosses the await.
    /// </summary>
    private static MessageBuffer HostQuestion(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Watcher, WatcherPath, "org.freedesktop.DBus.Properties", "Get", "ss");
        writer.WriteString(Watcher);
        writer.WriteString("IsStatusNotifierHostRegistered");
        return writer.CreateMessage();
    }

    /// <summary>The one connection, made on first use; a session bus that is not there fails once and is asked for never again.</summary>
    private async Task<DBusConnection?> ConnectAsync(CancellationToken cancellationToken)
    {
        if (_connection is { } open)
        {
            return open;
        }

        if (_connectionFailed || DBusAddress.Session is not { } address)
        {
            return null;
        }

        try
        {
            var made = new DBusConnection(new DBusConnectionOptions(address) { AutoConnect = false });
            await made.ConnectAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
            _connection = made;
            return made;
        }
        catch (Exception exception) when (exception is DBusExceptionBase or DBusConnectFailedException or ObjectDisposedException or OperationCanceledException or IOException or SocketException)
        {
            _connectionFailed = true;
            return null;
        }
    }

    /// <summary>Disposes a set of bus watches as one.</summary>
    private sealed class Watch(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
