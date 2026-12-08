using DriveLinux.Service.Sessions;
using DriveLinux.Sync;

namespace DriveLinux.Service.Remote;

/// <summary>
/// What the service does once Proton refuses its session's refresh. The refusal ends the running session for good, yet
/// the stored session can still work: Proton has refused a refresh token with its invalid-token answer and accepted the
/// same token later, and restarting the service resumes from the store. So the stored session is proved by exchanging its
/// refresh token. Proved alive, its new tokens are stored and the service asks to restart onto them. Refused, the roots
/// stay signed out and the proof is made again after a wait that doubles from <see cref="Retry"/> up to
/// <see cref="LongestWait"/>, for as long as Proton refuses it, so a refusal Proton later withdraws needs no sign-in to be
/// undone. Unproved, the proof is made again after <see cref="Retry"/>. A session ended by signing out from this computer
/// is never proved, and a proof still running when that happens is not acted on.
/// </summary>
/// <param name="prove">Exchanges the stored refresh token once, handing what Proton answered a failed exchange to the given callback, and says what that proves.</param>
/// <param name="state">The running session's state, whose reason says why it ended.</param>
/// <param name="log">Receives a line for each proof begun, each answer Proton gave a failed exchange and each outcome.</param>
/// <param name="time">The clock the waits between proofs are measured by.</param>
internal sealed class RefusedSessionRecovery(Func<CancellationToken, Action<string>, Task<StoredSessionProof>> prove, ISessionState? state, Action<string> log, TimeProvider time)
{
    /// <summary>How long an unproved stored session waits before it is proved again, and the first wait after a refusal.</summary>
    public static TimeSpan Retry { get; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The longest wait between proofs of a refused session: one refresh request an hour, within the exponential backoff
    /// Proton asks of third-party clients, for a session Proton has truly ended.
    /// </summary>
    public static TimeSpan LongestWait { get; } = TimeSpan.FromHours(1);

    private Task<StoredSessionProof>? _running;
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private int _refusals;
    private bool _settled;

    /// <summary>Gets whether the stored session was proved alive, so the service should restart onto it.</summary>
    public bool RestartRequested { get; private set; }

    /// <summary>The wait after the given number of refusals in a row: <see cref="Retry"/> doubled each time, never beyond <see cref="LongestWait"/>.</summary>
    public static TimeSpan WaitAfterRefusals(int refusals)
    {
        var wait = Retry;
        for (var refusal = 1; refusal < refusals && wait < LongestWait; refusal++)
        {
            wait += wait;
        }

        return wait < LongestWait ? wait : LongestWait;
    }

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
                    _refusals++;
                    var wait = WaitAfterRefusals(_refusals);
                    _next = time.GetUtcNow() + wait;
                    log($"Proton refused the stored session's refresh token as well (refusal {_refusals}); every root stays signed out, and the stored session is proved again in {wait.TotalMinutes:0} minutes unless the account signs in first.");
                    break;

                default:
                    _next = time.GetUtcNow() + Retry;
                    log(finished switch
                    {
                        { IsFaulted: true } => $"The stored session could not be proved: {StoredSessionCheck.Describe(finished.Exception!.GetBaseException())}; it is proved again in {Retry.TotalMinutes:0} minutes.",
                        { IsCanceled: true } => $"The proof of the stored session was interrupted before it finished; it is proved again in {Retry.TotalMinutes:0} minutes.",
                        _ => $"The stored session could not be proved either way; it is proved again in {Retry.TotalMinutes:0} minutes.",
                    });
                    break;
            }

            return;
        }

        if (_running is null && time.GetUtcNow() >= _next)
        {
            log(_refusals == 0
                ? "Proton refused this service's session refresh; the stored session is proved by exchanging its refresh token."
                : "The stored session Proton refused is proved again by exchanging its refresh token.");
            _running = prove(cancellationToken, answer => log($"Proton answered the stored session's refresh with {answer}"));
        }
    }
}
