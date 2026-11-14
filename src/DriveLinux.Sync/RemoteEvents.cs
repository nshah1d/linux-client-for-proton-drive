using Proton.Drive.Shared.Repository;

namespace DriveLinux.Sync;

/// <summary>
/// An event source that keeps its cursor in the engine's remote adapter database. The engine records each batch's
/// cursor through the batch's processed callback, on its own scheduler and connection, so the cursor is committed with
/// the tree changes those events produced, and is quarantined or discarded together with that tree.
/// </summary>
public interface IEngineCursorSource
{
    /// <summary>Gives the source the remote adapter's property store; called once the engine host exists, before it starts.</summary>
    /// <param name="properties">The store for the source's own reads and writes, from outside the engine's units.</param>
    /// <param name="onScheduler">
    /// The same store for a batch's processed callback, which the engine runs inside a unit of the store's scheduler, where
    /// waiting for that scheduler would never end.
    /// </param>
    void UseCursorStore(IPropertyRepository properties, IPropertyRepository onScheduler);
}

/// <summary>
/// An event source whose reading stops when the pass it serves is cancelled. The engine asks for events without a
/// token, so the pass's own token is given to the source before the engine runs and taken back after.
/// </summary>
public interface ICancellableEventSource
{
    /// <summary>Gives the source the token of the pass under way, or <see cref="CancellationToken.None"/> between passes.</summary>
    void UseCancellation(CancellationToken cancellationToken);
}

/// <summary>
/// An event source that takes the verifier's differences still standing after their second reading and delivers each, in
/// its own reading and after the feed, as the entry a feed change about the same node gives, so every layer a feed change
/// passes sees it. A hand-over batch records no cursor and asks for no whole read.
/// </summary>
public interface IRemoteHandOver
{
    /// <summary>Takes differences to deliver, each with the folder it was seen in; one already waiting is kept once.</summary>
    void HandOver(IReadOnlyCollection<VerifierCandidate> differences);

    /// <summary>Gets how many differences wait to be delivered.</summary>
    int AwaitingHandOver { get; }
}

/// <summary>An event source that can report why remote changes are not being read, so a root is never called up to date while they are not.</summary>
public interface IEventSourceStatus
{
    /// <summary>Gets why the last attempt to read changes stopped, or null when it read everything up to the present.</summary>
    string? Problem { get; }
}
