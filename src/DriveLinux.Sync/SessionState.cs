namespace DriveLinux.Sync;

/// <summary>
/// Whether the account session a root's remote side runs under still stands. A root whose session has ended is reported
/// signed out and runs no pass, so its queued local work waits untouched until the account is signed in again.
/// </summary>
public interface ISessionState
{
    /// <summary>Gets why the session ended, or null while it stands.</summary>
    string? Ended { get; }
}
