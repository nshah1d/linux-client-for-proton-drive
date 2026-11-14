namespace DriveLinux.Local;

/// <summary>
/// Paces a run of directory listings by the machine's pressure: every <paramref name="every"/>th listing waits on the
/// pacer before it is read, so pressure without end slows a whole read by at most one floor for that many folders
/// rather than one for each, and a quiet machine pays three small reads of /proc for that many folders.
/// </summary>
public sealed class ListingGate(PressurePacer pacer, int every)
{
    private int _listings;

    /// <summary>Gets the pacer consulted on every <see cref="Every"/>th listing.</summary>
    public PressurePacer Pacer => pacer;

    /// <summary>Gets how many listings pass for each one that waits on the pacer.</summary>
    public int Every => every;

    /// <summary>Gets how many listings have passed the gate.</summary>
    public int Listings => Volatile.Read(ref _listings);

    /// <summary>Waits, when this listing is one the pacer is consulted for, until it may be read.</summary>
    /// <exception cref="OperationCanceledException">The token is cancelled while the listing is held.</exception>
    public async ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _listings) % every == 0)
        {
            await pacer.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
