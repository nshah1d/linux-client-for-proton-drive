using System.Globalization;
using DriveLinux.Sync;

namespace DriveLinux.Service;

/// <summary>How often the service looks for work, how long it waits between passes, and how long a stop waits.</summary>
/// <param name="Tick">How often the watchers and waiting reconciles are looked at; each look reads nothing from Proton.</param>
/// <param name="RemoteInterval">The longest a settled root waits for a pass, and so the latest remote changes arrive.</param>
/// <param name="FirstBackoff">The wait after the first pass a failure ended.</param>
/// <param name="LongestBackoff">The wait the backoff doubles up to while passes keep failing.</param>
/// <param name="StopGrace">How long a stop lets a running pass end on its own before cancelling it.</param>
/// <param name="LocalVerification">How often every root's local tree is read whole, to find writes no event reported.</param>
internal sealed record ServiceTiming(TimeSpan Tick, TimeSpan RemoteInterval, TimeSpan FirstBackoff, TimeSpan LongestBackoff, TimeSpan StopGrace, TimeSpan LocalVerification)
{
    public static ServiceTiming Default { get; } = new(
        Tick: TimeSpan.FromSeconds(2),
        RemoteInterval: TimeSpan.FromSeconds(30),
        FirstBackoff: TimeSpan.FromSeconds(30),
        LongestBackoff: TimeSpan.FromMinutes(5),
        StopGrace: TimeSpan.FromSeconds(60),
        LocalVerification: TimeSpan.FromHours(1));
}

/// <summary>
/// The running service's loop over one driver. Each root keeps its own schedule: it is passed at start, when its
/// watcher holds changes, when an admitted reconcile waits, and otherwise once every remote interval, so a change on the
/// web arrives within it. A root left pending with work still to do is passed again at once. A root that failed, or
/// ended pending with failing items, starts its own backoff, doubling from the first wait to the longest: while it lasts
/// only its timer, a reconcile and the verification interval pass it, so a dead link or a refusing remote is not asked
/// again at every local change, and every other root keeps its own schedule. A pass that leaves the root without failure ends its backoff. Once every
/// local verification interval, every root is asked to read its local tree whole and is passed, because a write through
/// a memory mapping raises no event and is found only by reading. A whole read's cost follows the size of the tree, so
/// the next one waits at least <see cref="VerificationShare"/> times as long as the last took: a root large enough that
/// reading it takes minutes is read less often rather than spending most of every hour reading. Given a pacer, Proton is
/// checked beyond its feed by each root's background walk, which runs beside the passes and hands the engine only the
/// differences it proves, so no pass reads a remote folder whole on a schedule and holds the root's local changes while
/// it reads. Each
/// root's state is written to the log when it changes, and every local whole read once it has passed, with the state
/// each root reached.
/// </summary>
/// <remarks>
/// A stop starts no further pass and asks a running one to end before its next engine pass, so transfers under way
/// finish; a pass still running when the grace runs out is cancelled, its reading of remote changes with it. Either way
/// the roots keep their journal, and the next start continues from it.
/// </remarks>
/// <param name="driver">The driver whose roots the host passes.</param>
/// <param name="timing">The tick, intervals, backoff and stop grace the host keeps.</param>
/// <param name="log">Where each root's changed state, each local whole read and a pass cancelled at the stop are written.</param>
/// <param name="time">The clock the host's waits and schedule are kept by.</param>
/// <param name="everyTick">Run at the start of every tick, before anything else that tick does; null runs nothing.</param>
/// <param name="walkPacer">
/// The pacer each listing of the background verifier's walks waits on; with one, the walks run beside the passes until
/// the stop and are waited for at its end, and with none no root is walked.
/// </param>
internal sealed class ServiceHost(SyncDriver driver, ServiceTiming timing, TextWriter log, TimeProvider time, Action? everyTick = null, DriveLinux.Local.PressurePacer? walkPacer = null)
{
    /// <summary>The most engine passes one root may run in one driver pass before it is reported pending.</summary>
    public const int EnginePasses = 40;

    /// <summary>How many times its own duration the next whole read waits at least, so reading takes at most a twentieth of the time.</summary>
    public const int VerificationShare = 20;

    private readonly Dictionary<int, string> _reported = [];
    private readonly Dictionary<int, DateTimeOffset> _due = [];
    private readonly Dictionary<int, TimeSpan> _backoff = [];

    public async Task RunAsync(CancellationToken stop)
    {
        using var abort = new CancellationTokenSource();
        using var stopping = stop.Register(() =>
        {
            driver.RequestStop();
            abort.CancelAfter(timing.StopGrace);
        });

        var local = new Verification("local", time.GetUtcNow() + timing.LocalVerification, timing.LocalVerification, driver.RequestLocalVerification);
        var walks = walkPacer is null ? Task.CompletedTask : Task.Run(() => driver.RunWalksAsync(walkPacer, stop), CancellationToken.None);
        try
        {
            await RunPassesAsync(local, abort, stop).ConfigureAwait(false);
        }
        finally
        {
            await walks.ConfigureAwait(false);
        }
    }

    private async Task RunPassesAsync(Verification local, CancellationTokenSource abort, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            everyTick?.Invoke();
            if (local.Request(time.GetUtcNow()))
            {
                _due.Clear();
            }

            var now = time.GetUtcNow();
            var reconcile = driver.ReconcileRequested;
            var localChanges = driver.LocalChangesPending;

            // A root never passed is due; a reconcile passes every root; local changes pass every root not backing off.
            bool Due(int rootId) =>
                reconcile
                || !_due.TryGetValue(rootId, out var at)
                || at <= now
                || (localChanges && !_backoff.ContainsKey(rootId));

            if (driver.RootIds().Any(Due))
            {
                IReadOnlyList<RootStatus> statuses;
                try
                {
                    statuses = await driver.PassAsync(EnginePasses, abort.Token, Due).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    await log.WriteLineAsync("A pass still running at the end of the stop's grace was cancelled; its roots continue from the journal at the next start.").ConfigureAwait(false);
                    break;
                }

                await ReportAsync(statuses).ConfigureAwait(false);
                Schedule(statuses);

                // The pass after a verification request is the one that read every root's local tree whole. Its line is
                // written even when no root's state changed, because a whole read that finds nothing is otherwise
                // indistinguishable from none.
                if (local.Passed(time.GetUtcNow(), statuses) is { } line)
                {
                    await log.WriteLineAsync(line).ConfigureAwait(false);
                }
            }

            try
            {
                await Task.Delay(timing.Tick, time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Sets each passed root's next pass from the state it reached, starting, doubling or ending its own backoff.</summary>
    private void Schedule(IReadOnlyList<RootStatus> statuses)
    {
        var now = time.GetUtcNow();
        foreach (var status in statuses)
        {
            if (status.State == RootState.Failed || (status.State == RootState.Pending && status.Failures.Count > 0))
            {
                var backoff = _backoff.TryGetValue(status.RootId, out var previous) ? Min(previous * 2, timing.LongestBackoff) : timing.FirstBackoff;
                _backoff[status.RootId] = backoff;
                _due[status.RootId] = now + backoff;
            }
            else
            {
                _backoff.Remove(status.RootId);
                _due[status.RootId] = now + (status.State == RootState.Pending ? TimeSpan.Zero : timing.RemoteInterval);
            }
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>One kind of whole read, named by <paramref name="kind"/>: when it is next due, and when the one asked for began.</summary>
    private sealed class Verification(string kind, DateTimeOffset due, TimeSpan interval, Action request)
    {
        private DateTimeOffset _due = due;
        private DateTimeOffset? _began;

        /// <summary>Asks for the read when it is due, returning whether it did.</summary>
        public bool Request(DateTimeOffset now)
        {
            if (now < _due)
            {
                return false;
            }

            request();
            _began = now;
            _due = now + interval;
            return true;
        }

        /// <summary>
        /// Sets the next read from how long the one asked for took, once the pass that made it has returned, and returns
        /// the line reporting it: how long it took, the state each root it read reached, and when the next is due. Null
        /// when no read was asked for.
        /// </summary>
        public string? Passed(DateTimeOffset now, IReadOnlyList<RootStatus> statuses)
        {
            if (_began is not { } began)
            {
                return null;
            }

            _due = NextVerification(began, now - began, interval);
            _began = null;
            var roots = string.Join(", ", statuses.Select(status => $"root {status.RootId} {status.State}"));
            return string.Create(CultureInfo.InvariantCulture, $"{kind} whole read of every root took {(now - began).TotalSeconds:F1} s: {roots}; next due {_due.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
        }
    }

    /// <summary>
    /// When the next whole read is due after one that began at <paramref name="began"/> and took <paramref name="took"/>:
    /// a verification interval later, or <see cref="VerificationShare"/> times its duration later when that is longer.
    /// </summary>
    internal static DateTimeOffset NextVerification(DateTimeOffset began, TimeSpan took, TimeSpan interval)
    {
        var share = took * VerificationShare;
        return began + (share > interval ? share : interval);
    }

    private async Task ReportAsync(IReadOnlyList<RootStatus> statuses)
    {
        foreach (var status in statuses)
        {
            var line = $"root {status.RootId} {status.Path}: {status.State}"
                + (status.Reason is { } reason ? $": {reason}" : string.Empty)
                + (status.Failures.Count > 0 ? $" ({status.Failures.Count} failing)" : string.Empty);
            if (_reported.GetValueOrDefault(status.RootId) != line)
            {
                _reported[status.RootId] = line;
                await log.WriteLineAsync(line).ConfigureAwait(false);
            }
        }
    }
}
