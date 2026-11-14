namespace DriveLinux.Sync;

/// <summary>
/// How many times the link to the remote has failed under a request: a read that timed out or could not connect, or any
/// request that could not connect at all. A pass ends once the count rises, whether at its lookup of the root's remote
/// folder or in its run, because every further request would wait out the same dead link; the root is reported pending
/// and the next driver pass tries again.
/// </summary>
public interface ILinkState
{
    /// <summary>Gets how many link failures have been seen so far.</summary>
    long Failures { get; }

    /// <summary>Gets the latest link failure with its innermost cause, or null before the first.</summary>
    string? LastFailure { get; }
}
