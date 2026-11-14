namespace DriveLinux.Sync;

/// <summary>How the verifier's walk loop paces itself beside the pacer: its waits between looks, its back-off and its cadence.</summary>
/// <param name="Idle">How long the loop waits before looking again when no root's walk had a step to take, so a resumed root's walk or one due again goes on within it and the pacer's wait.</param>
/// <param name="Busy">How long the loop waits before trying again when a root with a step to take found its gate held by its pass or its stop.</param>
/// <param name="FirstBackoff">How long a walk waits after the first listing that a condition of the link, the servers, the session, the root's own folder or the account's rate stopped, or after a turn that faulted.</param>
/// <param name="LongestBackoff">The wait the back-off doubles up to while such conditions continue.</param>
/// <param name="Interval">How long after a walk began the next begins, unless the walk took longer.</param>
internal sealed record WalkTiming(TimeSpan Idle, TimeSpan Busy, TimeSpan FirstBackoff, TimeSpan LongestBackoff, TimeSpan Interval)
{
    /// <summary>
    /// The service's timing: a look every five seconds while nothing walks, which reads one row of each root's place; a
    /// back-off from a minute to thirty, so a condition that lasts settles at two tries an hour; and a walk a day.
    /// </summary>
    public static WalkTiming Default { get; } = new(
        Idle: TimeSpan.FromSeconds(5),
        Busy: TimeSpan.FromSeconds(1),
        FirstBackoff: TimeSpan.FromMinutes(1),
        LongestBackoff: TimeSpan.FromMinutes(30),
        Interval: TimeSpan.FromDays(1));

    /// <summary>
    /// When the next walk begins after one that began at <paramref name="began"/> and finished at
    /// <paramref name="finished"/>: an interval after it began, or as it finished when it took longer than the interval.
    /// </summary>
    public DateTimeOffset NextWalk(DateTimeOffset began, DateTimeOffset finished) =>
        began + Interval > finished ? began + Interval : finished;

    /// <summary>The back-off after <paramref name="previous"/>: the first wait when there was none, else double the last, up to the longest.</summary>
    public TimeSpan NextBackoff(TimeSpan? previous) =>
        previous is not { } last ? FirstBackoff
        : last * 2 < LongestBackoff ? last * 2
        : LongestBackoff;
}

/// <summary>
/// Which roots' walks wait out a back-off, and until when: one root's after a condition of the link, the servers, the
/// session or its own folder, or a turn that faulted, and every root's after Proton limited the account's rate, since
/// Proton limits the account rather than one folder. Each wait doubles the one before it up to the longest, and a step
/// that moves a root's walk ends that root's wait and the account's, so the next begins again from the first. Waits are
/// measured by the time provider's timestamps, which a step of the wall clock does not move, as the pacer's are. It is
/// used by the walk loop alone, on one flow at a time.
/// </summary>
internal sealed class WalkWaits(WalkTiming timing, TimeProvider time)
{
    private readonly Dictionary<int, Wait> _roots = [];
    private Wait? _account;

    /// <summary>Whether the root's walk, or every walk, is still waiting.</summary>
    public bool Holds(int rootId) =>
        (_account is { } account && account.Holds(time)) || (_roots.TryGetValue(rootId, out var root) && root.Holds(time));

    /// <summary>Starts or doubles the root's own wait, from now.</summary>
    public void Waited(int rootId) =>
        _roots[rootId] = Next(_roots.TryGetValue(rootId, out var root) ? root.Length : null);

    /// <summary>Starts or doubles every root's wait, from now.</summary>
    public void RateLimited() => _account = Next(_account?.Length);

    /// <summary>Ends the root's wait and the account's, once a step of the root's walk has moved it.</summary>
    public void Moved(int rootId)
    {
        _roots.Remove(rootId);
        _account = null;
    }

    private Wait Next(TimeSpan? previous) => new(timing.NextBackoff(previous), time.GetTimestamp());

    /// <summary>One wait: how long it is, and the timestamp it began at.</summary>
    private sealed record Wait(TimeSpan Length, long Began)
    {
        /// <summary>Whether less than the wait's length has passed since it began.</summary>
        public bool Holds(TimeProvider time) => time.GetElapsedTime(Began) < Length;
    }
}
