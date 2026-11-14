using DriveLinux.Sync;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DriveLinux.Testing;

/// <summary>
/// A synthetic event source seen without its hand-over, as a source that takes none is: its feed, cursor, status and
/// whole reads are the inner source's own, so a route that hands differences over where it can reads the root whole
/// here instead.
/// </summary>
public sealed class EventLogWithoutHandOver<TId>(SyntheticEventLog<TId> inner) : IEventLogClient<TId>, IEngineCursorSource, IEventSourceStatus, IRemoteWholeRead
{
    public event EventHandler<EventLogEntriesReceivedEventArgs<TId>>? LogEntriesReceived
    {
        add => inner.LogEntriesReceived += value;
        remove => inner.LogEntriesReceived -= value;
    }

    public string? Problem => inner.Problem;

    public WholeReads WholeReads => inner.WholeReads;

    public void Enable() => inner.Enable();

    public void Disable() => inner.Disable();

    public Task GetEventsAsync() => inner.GetEventsAsync();

    public void UseCursorStore(IPropertyRepository properties, IPropertyRepository onScheduler) => inner.UseCursorStore(properties, onScheduler);

    public void RequestWholeRead(WholeReadCause cause) => inner.RequestWholeRead(cause);
}
