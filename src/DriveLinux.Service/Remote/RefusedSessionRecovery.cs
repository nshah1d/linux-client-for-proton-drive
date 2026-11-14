using DriveLinux.Service.Sessions;
using DriveLinux.Sync;

namespace DriveLinux.Service.Remote;

/// <summary>
/// What the service does once Proton refuses its session's refresh. The refusal ends the running session for good, yet
/// the stored session can still work, as when Proton refused the running process alone; restarting the service resumes
/// from the store. So the stored session is proved by exchanging its refresh token: proved alive, its new tokens are
/// stored and the service asks to restart onto them; proved ended, the roots stay signed out until a sign-in; unproved,
/// the proof is tried again after <see cref="Retry"/>. A session ended by signing out from this computer is never proved.
/// </summary>
/// <param name="prove">Exchanges the stored refresh token once and says what that proves.</param>
/// <param name="state">The running session's state, whose reason says why it ended.</param>
/// <param name="log">Receives a line for each proof begun and each outcome.</param>
/// <param name="time">The clock the wait before a proof is tried again is measured by.</param>
internal sealed class RefusedSessionRecovery(Func<CancellationToken, Task<StoredSessionProof>> prove, ISessionState? state, Action<string> log, TimeProvider time)
{
    /// <summary>How long an unproved stored session waits before it is proved again.</summary>
    public static TimeSpan Retry { get; } = TimeSpan.FromMinutes(5);

    private Task<StoredSessionProof>? _running;
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private bool _settled;

    /// <summary>Gets whether the stored session was proved alive, so the service should restart onto it.</summary>
    public bool RestartRequested { get; private set; }

    /// <summary>Looks at the session once, beginning a proof when one is due and acting on one that has finished.</summary>
    public void Tick(CancellationToken cancellationToken)
    {
        if (_settled || state?.Ended != ProtonRemoteDrive.RefusedReason)
        {
            return;
        }

        if (_running is { IsCompleted: true } finished)
        {
            _running = null;
            switch (finished.IsCompletedSuccessfully ? finished.Result : StoredSessionProof.Unproved)
            {
                case StoredSessionProof.Alive:
                    log("Proton accepted the stored session's refresh token and its new tokens are stored; the service restarts to resume on them.");
                    RestartRequested = true;
                    _settled = true;
                    break;

                case StoredSessionProof.Ended:
                    log("Proton refused the stored session's refresh token as well, so the session has ended; every root stays signed out until the account signs in again.");
                    _settled = true;
                    break;

                default:
                    _next = time.GetUtcNow() + Retry;
                    log($"The stored session could not be proved either way; it is proved again in {Retry.TotalMinutes:0} minutes.");
                    break;
            }

            return;
        }

        if (_running is null && time.GetUtcNow() >= _next)
        {
            log("Proton refused this service's session refresh; the stored session is proved by exchanging its refresh token.");
            _running = prove(cancellationToken);
        }
    }
}
