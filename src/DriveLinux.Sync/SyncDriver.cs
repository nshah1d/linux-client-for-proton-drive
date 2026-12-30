using System.Globalization;
using DriveLinux.Local;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>Where a root stands after the driver's latest look at it.</summary>
public enum RootState
{
    /// <summary>The last pass settled with nothing left to do.</summary>
    UpToDate,

    /// <summary>The last pass ended with work still outstanding, which the next pass continues.</summary>
    Pending,

    /// <summary>Paused by request; nothing is dispatched until it is resumed or the time its pause names has passed.</summary>
    Paused,

    /// <summary>The root directory, or a directory above it, does not exist.</summary>
    SourceUnavailable,

    /// <summary>The root path leads to storage other than the registered one; an explicit decision is needed.</summary>
    StorageChanged,

    /// <summary>The root path cannot be read, so its storage cannot be proved.</summary>
    Unreadable,

    /// <summary>The engine reported a failure for this root; other roots are unaffected.</summary>
    Failed,

    /// <summary>
    /// Not every directory of the root can be watched within the user's watch limit, so the root is refused rather than
    /// watched in part; it is tried again at every pass.
    /// </summary>
    Unwatchable,

    /// <summary>
    /// The registered storage is mounted, but another file system presents the same identity, as a block-level copy does,
    /// so the source cannot be told apart and nothing is done until only one is mounted.
    /// </summary>
    StorageAmbiguous,

    /// <summary>
    /// The account session has ended, as when it is revoked or its refresh is refused; nothing is synchronised and
    /// nothing queued is dropped until the account is signed in again.
    /// </summary>
    SignedOut,

    /// <summary>
    /// This account can no longer reach the root's remote folder, because its share was withdrawn or it was deleted for
    /// good. No pass runs, the local folder is kept exactly as it is, and removing it is the local owner's decision.
    /// </summary>
    RemoteUnreachable,

    /// <summary>
    /// The remote refuses changes to the root's folder at this account's role, as when a share is lowered to viewing.
    /// Local changes are kept and listed as failing, nothing is removed on either side, and the run ends at the refusal.
    /// </summary>
    ChangesRefused,

    /// <summary>
    /// The root, with the roots registered before it, holds more than the number of files the service is supported with,
    /// counted on both sides before its first synchronisation and on its own side after it. Proton's sync engine keeps
    /// every file of every root in memory, so no pass runs and the engine learns nothing more of it; nothing is removed
    /// on either side, and the root runs again once a count finds it within the limit.
    /// </summary>
    BeyondSupportedSize,

    /// <summary>
    /// The service is starting the root: opening its stores and settling what the last stop left behind before its first
    /// pass. The reason names the step and how far it has gone; nothing is synchronised until the start ends.
    /// </summary>
    Starting,
}

/// <summary>
/// One root's state with the reason behind it, the coverage gaps its local client reports and the objects its exclusion
/// rules keep out, the items currently failing, as its latest pass left them; and, while a pass of the root is running,
/// when that pass began.
/// </summary>
/// <param name="RootId">The root's identifier in the registry.</param>
/// <param name="Path">The local folder the root is bound to.</param>
/// <param name="State">Where the root stands after the driver's latest look at it.</param>
/// <param name="Reason">Why the root stands in that state, or null when the state needs no reason.</param>
/// <param name="Coverage">The paths beneath the root its local client does not synchronise, each with the reason.</param>
/// <param name="Failures">The items the engine is failing on, as it last reported them.</param>
/// <param name="Generation">The root's operation generation, which an admission naming an earlier one is refused against.</param>
/// <param name="PassingSince">
/// When the pass running now began, or null between passes. While it is set the state is the previous pass's, and work
/// that pass did not see, such as a transfer under way, may be in progress, so an up to date state means only that the
/// root was up to date when that pass ended.
/// </param>
/// <param name="Exclusions">The root's exclusion rules as they stand, or null for a root that is not running.</param>
/// <param name="PassEndedAt">When the pass that left this state ended, or null before the root's first pass since the service started.</param>
/// <param name="LastSettledAt">
/// When a pass of the root last ended with it up to date, kept across restarts in the engine's remote store, or null when
/// none has since that store was created.
/// </param>
/// <param name="LocalChangesWaitingSince">
/// When a local change was first found waiting in the root's watcher, unread by the engine, or null while none waits. It
/// stays set while a pass reads Proton, since the engine reads local changes only after Proton's, so its age is how long
/// the oldest unsent change has waited for that.
/// </param>
/// <param name="WholeRead">The whole read of the root's remote folder under way, or null while none is.</param>
/// <param name="VerifierWalkDue">
/// Whether a request that joined a whole read left a verifier walk due, begun once no read is under way; kept across a
/// restart in the root's verifier place where the place could take it.
/// </param>
/// <param name="Verifier">The root's background verifier as it stands, or null for a root that is not running or whose place closed as status was read.</param>
/// <param name="Offline">
/// Whether the latest pass ended at its lookup of the root's remote folder because Proton could not be reached, so
/// nothing was synchronised; the root stays pending and its next pass tries again. A link lost later in a pass ends the
/// engine's run with the failing item listed and leaves this false, since the account's failure count that run ends on
/// may have been raised by another root's request.
/// </param>
public sealed record RootStatus(
    int RootId,
    string Path,
    RootState State,
    string? Reason,
    IReadOnlyCollection<CoverageGap> Coverage,
    IReadOnlyList<ItemFailure> Failures,
    long Generation = 0,
    DateTimeOffset? PassingSince = null,
    IReadOnlyList<string>? Exclusions = null,
    DateTimeOffset? PassEndedAt = null,
    DateTimeOffset? LastSettledAt = null,
    DateTimeOffset? LocalChangesWaitingSince = null,
    WholeReadStatus? WholeRead = null,
    bool VerifierWalkDue = false,
    VerifierStatus? Verifier = null,
    bool Offline = false);

/// <summary>
/// A root's background verifier as status shows it: why the root has none, or where its walk stands, beside the folders
/// the engine's remote store held at its last count, against which the folders listed show the walk's progress.
/// </summary>
/// <param name="Problem">Why the root has no verifier, or why its place could not be read, or null when neither is so.</param>
/// <param name="BeganAt">When the walk under way, or the last one, began.</param>
/// <param name="FinishedAt">When that walk finished, or null while folders remain to list.</param>
/// <param name="LastFinishedAt">When a walk of the root last finished, kept through a walk begun again.</param>
/// <param name="FoldersListed">The folders that walk has listed and compared so far.</param>
/// <param name="FoldersRemaining">The folders that walk still has to list.</param>
/// <param name="FoldersKnown">The folders the engine's remote store held at its last count, or null before the first.</param>
/// <param name="Reasons">How often each reason stopped a listing of the walk, gaps and waits alike.</param>
/// <param name="StandingGaps">The folders whose tries ran out, held as gaps for the rest of the walk.</param>
/// <param name="Candidates">
/// The differences found and not yet settled: those waiting for their second reading or their hand-over, and those
/// handed over until a reading after a later pass finds both sides agreeing.
/// </param>
/// <param name="HandedOver">The hand-overs made since the walk began, a difference handed over again counting each time.</param>
public sealed record VerifierStatus(
    string? Problem,
    DateTimeOffset? BeganAt = null,
    DateTimeOffset? FinishedAt = null,
    DateTimeOffset? LastFinishedAt = null,
    long FoldersListed = 0,
    long FoldersRemaining = 0,
    long? FoldersKnown = null,
    IReadOnlyList<VerifierReasonCount>? Reasons = null,
    long StandingGaps = 0,
    long Candidates = 0,
    long HandedOver = 0);

/// <summary>How often one reason stopped a listing of a walk.</summary>
public sealed record VerifierReasonCount(VerifierGapReason Reason, long Count);

/// <summary>
/// A whole read of a root's remote folder under way: why, since when, the remote folder listings the root has made since
/// the pass that delivered it began, the folders the engine's remote store held at the last count, and when the read should
/// end at the rate so far, or null before a listing has given a rate.
/// </summary>
public sealed record WholeReadStatus(IReadOnlyList<WholeReadCause> Causes, DateTimeOffset BeganAt, long FoldersListed, long? FoldersKnown, DateTimeOffset? ExpectedEnd);

/// <summary>One root's engine activity: the items under way, and the most recently finished, newest first.</summary>
public sealed record RootActivity(int RootId, IReadOnlyList<ItemActivity> InProgress, IReadOnlyList<ItemActivity> Recent);

/// <summary>The work one root's passes have done: in total since the root started, and in its last completed pass.</summary>
public sealed record RootWork(int RootId, IReadOnlyDictionary<WorkKind, long> Total, IReadOnlyDictionary<WorkKind, long>? LastPass);

/// <summary>
/// The remote side of one root: its client, its event source, the identity of its remote folder, the reads the
/// deletion guard and attempt records need, the volume its node identities are reported under, and the Trash
/// operations the recovery actions use, the account session it runs under, and the state of its link. Without an
/// inspector neither guard can run, without Trash operations the actions that reach Proton's Trash are refused, without
/// a session the root is never reported signed out, and without a link state only network errors the engine itself
/// reports end a run.
/// </summary>
public sealed record RemoteReplica(IFileSystemClient<string> Client, IEventLogClient<string> Events, string RootId, IRemoteInspector? Inspector = null, int VolumeId = 1, IRemoteTrash? Trash = null, ISessionState? Session = null, ILinkState? Link = null);

/// <summary>
/// Runs synchronisation passes over every registered root. Each root has its own engine host and state directory, so a
/// root that fails, disappears or is paused never holds another back. Before each pass the root is proved to be its
/// registered storage; an unproved or paused root is not run, and its remote removals are refused at commit.
/// </summary>
public sealed partial class SyncDriver : IAsyncDisposable
{
    /// <summary>
    /// The version of the names the client gives remote objects locally. A change of naming, such as Proton-native
    /// documents gaining their placeholder extension, renames nothing on Proton, so Proton sends no change for it; a
    /// root whose engine state was written under an earlier naming is read whole from Proton once, at its next start,
    /// so the engine sees every object under the name it now has.
    /// </summary>
    internal const int Naming = 1;

    private const string EpochFileName = "epoch";
    private const string BaselineStore = "ContentBaselines.sqlite";
    private static readonly string[] EngineStores = EngineSchema.Stores;

    private readonly string _stateDirectory;
    private readonly RootRegistry _registry;
    private readonly Func<RegisteredRoot, RemoteReplica> _remoteFor;
    private readonly ILoggerFactory _loggerFactory;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, RootRuntime> _roots = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, RootStatus> _latest = new();

    /// <summary>Why a registered root's status is pending before any pass of it since the service started has finished.</summary>
    private const string NotYetPassed = "Waiting for the first sync check";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, DateTimeOffset> _passStarted = new();

    /// <summary>Registered roots whose runtime could not be started, with why; each is tried again at every pass.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _unstarted = new();

    /// <summary>Roots being started, each with the step its start has reached, for status while the start runs.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _starting = new();
    private readonly SemaphoreSlim _admissions = new(1, 1);
    private readonly SemaphoreSlim _passing = new(1, 1);
    private readonly TransferBudget _transfers = new();
    private readonly OperationJournal _journal;
    private readonly RootLifecycle _lifecycle;
    private long? _recoveryBudget;
    private volatile bool _stopRequested;
    private int _disposed;

    /// <summary>
    /// How often each root's watcher is asked whether a change waits unread in its queue. The stamp is only as fine as this,
    /// and each ask is one poll of the queue per root.
    /// </summary>
    private static readonly TimeSpan WaitingCheckPeriod = TimeSpan.FromSeconds(1);

    private ITimer? _waitingCheck;

    /// <summary>1 while a check of the watchers' queues runs, so a check a busy watcher holds up is skipped rather than stacked behind it.</summary>
    private int _checkingWaiting;

    // The shape of a new set of engine stores, made once when a root's existing stores are first checked.
    private IReadOnlyList<IReadOnlySet<string>>? _engineSchema;

    /// <summary>The most files the service's roots may hold together, set from the memory it is given; null leaves their size unbounded.</summary>
    public int? SupportedFiles { get; init; }

    /// <summary>
    /// Stands in for the inotify watches the user may hold where the kernel's limit cannot be lowered, as in a test: a
    /// folder's plan is measured against it and each root's watcher is refused past it, with the kernel's wording. Null, as
    /// in the service, reads the kernel's limit at a plan and leaves the kernel to enforce it.
    /// </summary>
    internal Func<long?>? UserWatchLimit { get; init; }

    /// <summary>The gate every root's directory listings pass before they are read; null lists without pacing.</summary>
    public ListingGate? ListingGate { get; init; }

    public SyncDriver(string stateDirectory, RootRegistry registry, Func<RegisteredRoot, RemoteReplica> remoteFor, ILoggerFactory loggerFactory, TimeProvider time)
    {
        _stateDirectory = stateDirectory;
        _registry = registry;
        _remoteFor = remoteFor;
        _loggerFactory = loggerFactory;
        Time = time;
        _journal = new OperationJournal(Path.Combine(stateDirectory, "journal.sqlite"));
        _lifecycle = new RootLifecycle(stateDirectory, registry, _journal, time);
    }

    /// <summary>
    /// Receives a line as each step of a root's start begins and as the start ends, so a start that takes a long time is
    /// visible in the service's log rather than silent until the root is served, and a line for each root that did not
    /// stop cleanly when the driver is disposed.
    /// </summary>
    public Action<string>? LifecycleLog { get; set; }

    /// <summary>Wraps each root's local client as the engine sees it, so faults can be placed between the engine and the disk.</summary>
    internal Func<IFileSystemClient<long>, IFileSystemClient<long>>? LocalClientDecorator { get; set; }

    /// <summary>Wraps each root's remote client as the engine sees it, above the attempt guard and the commit gate.</summary>
    internal Func<IFileSystemClient<string>, IFileSystemClient<string>>? RemoteClientDecorator { get; set; }

    /// <summary>Raised when a root's deletion guard has preserved unique bytes and has not yet passed its batch on.</summary>
    internal event Action? DeletionGuardPreserved;

    /// <summary>Raised with the root's identity before its deletion guard pairs a held deletion between the engine's runs.</summary>
    internal event Action<int>? DeletionGuardPairing;

    /// <summary>
    /// Called after each durable step a stop can fall between: adding, withdrawing, removing and rebinding a root, named
    /// <c>add:registered</c>, <c>add:started</c>, <c>add:withdrawn</c>, <c>remove:stopped</c>, <c>remove:retired</c>,
    /// <c>remove:cancelled</c>, <c>remove:archived</c> and <c>rebind:bound</c>, the admission of a Trash recovery
    /// operation, named by its kind as <c>purge:admitted</c>, and a change of exclusion rules or bandwidth limits, named
    /// <c>set_exclusions:admitted</c>, <c>set_exclusions:committed</c>, <c>set_bandwidth:admitted</c> and
    /// <c>set_bandwidth:committed</c>.
    /// </summary>
    internal Action<string>? Step
    {
        get => _lifecycle.Step;
        set => _lifecycle.Step = value;
    }

    /// <summary>
    /// Sets the most bytes each root's recovery area may hold, or null for no bound. Reaching it refuses further moves
    /// into the area, so the removals and preservations that need one wait; nothing in the area is removed to make room.
    /// </summary>
    public void SetRecoveryBudget(long? bytes)
    {
        _recoveryBudget = bytes;
        foreach (var runtime in _roots.Values)
        {
            runtime.Local.Recovery.BudgetBytes = bytes;
        }
    }

    /// <summary>The journal of remote attempts and conflicts waiting for a decision.</summary>
    public OperationJournal Journal => _journal;

    public TimeProvider Time { get; }

    /// <summary>
    /// Starts an engine host for every registered root not yet running, after completing whatever a stop left of a root
    /// being added, removed or rebound. It holds the passes' turn while it does, so a pass or a root's admission that
    /// arrives meanwhile, as one through a control socket already listening can, waits for the roots to be started.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _passing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _lifecycle.SettleAtStart();
            EndSuppressionsOutsideMappings();
            ApplyBandwidth();
            foreach (var root in _registry.Roots())
            {
                if (!_roots.ContainsKey(root.Id))
                {
                    await TryStartRootAsync(root, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _passing.Release();
        }

        ApplyAdmitted();
        _waitingCheck ??= Time.CreateTimer(_ => NoteWaitingChanges(), null, WaitingCheckPeriod, WaitingCheckPeriod);
    }

    /// <summary>
    /// Asks every running root's watcher whether a change waits unread in its queue, from outside every pass, since a pass
    /// asks for local changes only once it has read Proton's. A check still running when the next falls due is not joined
    /// by it, and no failure but running out of memory leaves the callback, because an exception leaving a timer's callback
    /// ends the process.
    /// </summary>
    private void NoteWaitingChanges()
    {
        if (Interlocked.Exchange(ref _checkingWaiting, 1) == 1)
        {
            return;
        }

        try
        {
            foreach (var runtime in _roots.Values)
            {
                runtime.LocalEvents.NoteWaiting();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LifecycleLog?.Invoke($"a check of the watchers' queues failed and is made again in {WaitingCheckPeriod.TotalSeconds:F0} s: {exception.Message}");
        }
        finally
        {
            Volatile.Write(ref _checkingWaiting, 0);
        }
    }

    /// <summary>
    /// Starts a registered root, or records why it could not be started so the root is reported failed with the reason
    /// and tried again at every pass, while every other root runs.
    /// </summary>
    private async Task TryStartRootAsync(RegisteredRoot root, CancellationToken cancellationToken)
    {
        try
        {
            await StartRootAsync(root, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _unstarted[root.Id] = exception.Message;
        }
    }

    /// <summary>The lifecycle line for a root whose engine store faulted, closed so that its stores are opened again.</summary>
    internal const string FaultedStoreReopened = "Sync's saved data for this folder stopped accepting changes after an error, so the folder was closed and opened again";

    /// <summary>
    /// Stops and starts again every running root, of those <paramref name="include"/> selects, whose engine has marked one
    /// of its stores faulty. Such a root fails at every pass while its stores stay open, since the engine refuses every
    /// transaction after one it rolled back or a begin or commit that failed, and opening the stores again is what a
    /// restart of the service does for every root. Closing a store discards whatever the failed transaction left
    /// uncommitted, so each opens at its last commit, and the start settles what the stop left behind as it does after
    /// any stop. A start that fails leaves the root to be started at every pass, as one that failed at the service's
    /// start is.
    /// </summary>
    private async Task ReopenFaultedRootsAsync(Func<int, bool>? include, CancellationToken cancellationToken)
    {
        bool Faulted(RootRuntime runtime) => runtime.Host.FaultedStore is not null && (include?.Invoke(runtime.Root.Id) ?? true);
        if (!_roots.Values.Any(Faulted))
        {
            return;
        }

        // A runtime leaves the running roots only with both gates held, taken in the order a rebinding and a removal take
        // them, so no admission is acting on it as it goes, and it is started again before they are released, so none
        // finds it missing in between.
        await _admissions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _passing.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var runtime in _roots.Values.Where(Faulted).ToArray())
                {
                    if (_stopRequested)
                    {
                        return;
                    }

                    LifecycleLog?.Invoke($"root {runtime.Root.Id} {runtime.Root.Binding.Path}: {FaultedStoreReopened} (the {runtime.Host.FaultedStore} store)");
                    _roots.TryRemove(runtime.Root.Id, out _);

                    // Marked as not started before it stops, so a start that is cancelled leaves it to be started by the next
                    // pass rather than missing from every one.
                    _unstarted[runtime.Root.Id] = FaultedStoreReopened;
                    var stopProblem = await StopRuntimeAsync(runtime).ConfigureAwait(false);
                    if (stopProblem is not null)
                    {
                        LifecycleLog?.Invoke($"root {runtime.Root.Id} {runtime.Root.Binding.Path}: {stopProblem}");
                    }

                    if (_registry.Roots().FirstOrDefault(root => root.Id == runtime.Root.Id) is { } registered)
                    {
                        await TryStartRootAsync(registered, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _passing.Release();
            }
        }
        finally
        {
            _admissions.Release();
        }
    }

    /// <summary>
    /// Creates a registered root's runtime, settles what its journal and receipts say a stop left behind, and starts its
    /// engine host. A runtime that fails to start is disposed before the failure is raised. Each step is reported as the
    /// root's starting state and to <see cref="LifecycleLog"/> as it begins, and the start's length as it ends.
    /// </summary>
    private async Task StartRootAsync(RegisteredRoot root, CancellationToken cancellationToken)
    {
        var began = Time.GetUtcNow();
        void Starting(string step)
        {
            _starting[root.Id] = step;
            LifecycleLog?.Invoke($"root {root.Id} {root.Binding.Path}: starting: {step}");
        }

        try
        {
            Starting("opening saved sync data");
            await StartRuntimeAsync(root, Starting, cancellationToken).ConfigureAwait(false);
            LifecycleLog?.Invoke(string.Create(CultureInfo.InvariantCulture, $"root {root.Id} {root.Binding.Path}: started in {(Time.GetUtcNow() - began).TotalSeconds:F1} s"));
        }
        finally
        {
            _starting.TryRemove(root.Id, out _);
        }
    }

    private async Task StartRuntimeAsync(RegisteredRoot root, Action<string> starting, CancellationToken cancellationToken)
    {
        var runtime = CreateRuntime(root);
        try
        {
            foreach (var path in _registry.AdoptionHolds(root.Id))
            {
                runtime.Local.Adoption.Hold(path);
            }

            // A reclaim a stop interrupted leaves its entry under a name no listing reads; it is put back before anything lists the area.
            runtime.Local.Recoveries.RestoreInterruptedReclaims();
            await runtime.Host.StartAsync(cancellationToken).ConfigureAwait(false);
            if (_registry.Naming(root.Id) < Naming)
            {
                // The request is kept by the event source until a whole read is processed, so the naming can be recorded now.
                (runtime.Remote.Events as IRemoteWholeRead)?.RequestWholeRead(WholeReadCause.NamingChanged);
                _registry.SetNaming(root.Id, Naming);
            }

            if (!runtime.PendingAdoption && runtime.Attempts is { } attemptGuard)
            {
                starting("checking changes already sent to Proton Drive");
                var reported = -1;
                await attemptGuard.ReconcileAtStartAsync(
                    identity => runtime.Host.RemoteObject(identity, runtime.Remote.VolumeId),
                    cancellationToken,
                    RemovedByClient(root),
                    (done, total) =>
                    {
                        // A line for every hundredth folder keeps a long settlement visible without a line per folder.
                        if (done / 100 != reported)
                        {
                            reported = done / 100;
                            starting(string.Create(CultureInfo.InvariantCulture, $"checking folders created in Proton Drive, {done} of {total}"));
                        }
                    }).ConfigureAwait(false);
            }

            // A root whose path leads to other storage, or to nothing, would read every file a stop left as gone, so its
            // local writes wait for the first pass that proves it.
            if (runtime.Local.CheckRoot() == RootCheck.Verified)
            {
                starting("recovering local changes interrupted when the app stopped");
                RecoverLocalWrites(runtime);
            }
            else
            {
                runtime.LocalRecoveryDue = true;
            }
        }
        catch
        {
            // The start's own failure is the one reported; what the release could not stop is secondary to it.
            _ = await StopRuntimeAsync(runtime).ConfigureAwait(false);
            throw;
        }

        _roots[root.Id] = runtime;
        _unstarted.TryRemove(root.Id, out _);
    }

    /// <summary>
    /// Settles what a stop left of a root's local writes, on a root just proved its storage: each interrupted download is
    /// rolled back, settled or held for adoption, and each temporary file a crash left behind is removed. Every decision
    /// reads the files it describes, which on unproved storage would read as gone.
    /// </summary>
    private void RecoverLocalWrites(RootRuntime runtime)
    {
        // A rebuilt engine knows nothing the receipts describe, and adoption decides the files at their paths by their bytes.
        // The receipts stay open through it, because it reads no hidden name, and the pass that settles then settles them.
        if (!runtime.PendingAdoption)
        {
            var holds = runtime.Receipts.RecoverAtStart(
                runtime.Local.Receipts,
                (identity, name) => runtime.Host.KnowsLocalObject(identity, LocalCommitReceipts.LocalVolumeId, name),
                identity => runtime.Host.RemoteIdentityOfLocal(identity, LocalCommitReceipts.LocalVolumeId));
            if (holds.Count > 0)
            {
                _registry.HoldForAdoption(runtime.Root.Id, holds);
                foreach (var path in holds)
                {
                    runtime.Local.Adoption.Hold(path);
                }
            }
        }

        // Temporary files a download began and a crash left behind hold nothing the remote lacks.
        runtime.Receipts.RemoveAbandonedTemporaries(runtime.Local.Receipts);
        runtime.LocalRecoveryDue = false;
    }

    /// <summary>
    /// Registers a root with its adoption pending and starts it. Its first pass compares it with its remote folder and
    /// holds back every local file whose path also holds a remote file of the same size, so a file already present on
    /// both sides is adopted rather than duplicated under a name-clash copy; a comparison that fails is reported with the
    /// root's status and made again at the next pass.
    /// </summary>
    /// <remarks>
    /// A root that cannot be started once it is registered is withdrawn: it is retired with nothing of it ever
    /// synchronised, its state is archived, and the failure is raised. A stop before it is withdrawn leaves a
    /// registration the next start runs, with its adoption still pending.
    /// </remarks>
    /// <param name="binding">The storage the root is bound to, as probed when it was planned.</param>
    /// <param name="remoteRootId">The node identifier of the Proton folder the root synchronises with.</param>
    /// <param name="cancellationToken">
    /// Ends the reads of Proton that prove the remote folder apart from the registered roots' folders, and the root's
    /// start; a start it ends withdraws the registration and the cancellation is thrown on.
    /// </param>
    /// <param name="operationId">The operation adding the root, recorded on its registration.</param>
    /// <param name="exclusions">
    /// The root's exclusion rules, registered with it so its first pass, which starts with the root, already leaves out
    /// what they name on both sides.
    /// </param>
    /// <exception cref="RootRegistrationException">The root was refused, or could not be started and was withdrawn.</exception>
    public async Task<RegisteredRoot> RegisterAsync(LocalRootBinding binding, string remoteRootId, CancellationToken cancellationToken, string? operationId = null, IReadOnlyList<string>? exclusions = null)
    {
        _lifecycle.RefuseTheStateDirectory(binding.Path);
        await RefuseNestedRemoteFoldersAsync(remoteRootId, cancellationToken).ConfigureAwait(false);
        var root = _lifecycle.Register(binding, remoteRootId, operationId, exclusions);
        try
        {
            await StartRootAsync(root, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _unstarted.TryRemove(root.Id, out _);
            _lifecycle.Withdraw(root, operationId);
            if (exception is OperationCanceledException)
            {
                throw;
            }

            throw new RootRegistrationException($"Couldn't start syncing this folder, so it wasn't added: {exception.Message}", exception);
        }

        Step?.Invoke("add:started");
        return root;
    }

    /// <summary>
    /// Refuses a remote folder that lies inside, or holds, another root's remote folder, read through a registered root's
    /// inspector: two roots over one remote tree would plan the same objects twice and could delete each other's files. A
    /// chain that cannot be read in full refuses the registration rather than letting it through unproved.
    /// </summary>
    private async Task RefuseNestedRemoteFoldersAsync(string remoteRootId, CancellationToken cancellationToken)
    {
        var existing = _registry.Roots();
        if (existing.Count == 0)
        {
            return;
        }

        // Both directions are proved from Proton's answers, and an answer that cannot be had refuses: two roots over one
        // remote tree would each plan deletions of the other's files.
        var inspector = _roots.Values.Select(runtime => runtime.Remote.Inspector).FirstOrDefault(found => found is not null)
            ?? throw new RootRegistrationException("Couldn't compare this Proton Drive folder with folders already added because none is running. Start syncing those folders or remove them first");
        var above = await inspector.AncestryAsync(remoteRootId, cancellationToken).ConfigureAwait(false)
            ?? throw new RootRegistrationException("Couldn't locate this Proton Drive folder to check that it is separate from folders already synced");
        foreach (var root in existing)
        {
            if (above.Contains(root.RemoteRootId, StringComparer.Ordinal))
            {
                throw new RootRegistrationException($"This Proton Drive folder is inside the folder that syncs with {root.Binding.Path}");
            }

            var aboveExisting = await inspector.AncestryAsync(root.RemoteRootId, cancellationToken).ConfigureAwait(false)
                ?? throw new RootRegistrationException($"Couldn't locate the Proton Drive folder that syncs with {root.Binding.Path} to check that the folders are separate");
            if (aboveExisting.Contains(remoteRootId, StringComparer.Ordinal))
            {
                throw new RootRegistrationException($"This Proton Drive folder contains the folder that syncs with {root.Binding.Path}");
            }
        }
    }

    /// <summary>
    /// Refuses a remote folder to be created beneath <paramref name="under"/> when <paramref name="under"/> is, or lies
    /// inside, another root's remote folder. A folder that does not exist yet can hold no root's folder, so only this
    /// direction is read, and a chain that cannot be read in full refuses the plan rather than letting it through.
    /// </summary>
    private async Task RefuseInsideRemoteFoldersAsync(string under, CancellationToken cancellationToken)
    {
        var existing = _registry.Roots();
        if (existing.FirstOrDefault(root => root.RemoteRootId == under) is { } holder)
        {
            throw new RootRegistrationException($"The new Proton Drive folder would be inside the folder that syncs with {holder.Binding.Path}");
        }

        if (existing.Count == 0)
        {
            return;
        }

        var inspector = _roots.Values.Select(runtime => runtime.Remote.Inspector).FirstOrDefault(found => found is not null)
            ?? throw new RootRegistrationException("Couldn't compare the new Proton Drive folder with folders already added because none is running. Start syncing those folders or remove them first");
        var above = await inspector.AncestryAsync(under, cancellationToken).ConfigureAwait(false)
            ?? throw new RootRegistrationException("Couldn't locate this Proton Drive folder to check that it is separate from folders already synced");
        if (existing.FirstOrDefault(root => above.Contains(root.RemoteRootId, StringComparer.Ordinal)) is { } outer)
        {
            throw new RootRegistrationException($"The new Proton Drive folder would be inside the folder that syncs with {outer.Binding.Path}");
        }
    }

    /// <summary>
    /// Binds a root to different storage under a new epoch. The state recorded for the previous storage is quarantined,
    /// never reused, and the new storage is adopted against the remote folder at its next pass, as at registration:
    /// identical files are kept, files that differ are both kept under the engine's name-clash rule, and nothing is
    /// removed on either side.
    /// </summary>
    /// <param name="rootId">The registered root to bind.</param>
    /// <param name="binding">The storage it is bound to from now on.</param>
    /// <param name="cancellationToken">Ends the wait for the root's runtime to start on the new storage.</param>
    /// <param name="epoch">The new epoch, unique to this rebinding, or null for a fresh one.</param>
    public async Task<RegisteredRoot> RebindAsync(int rootId, LocalRootBinding binding, CancellationToken cancellationToken, string? epoch = null)
    {
        _lifecycle.RefuseTheStateDirectory(binding.Path);
        if (_roots.TryRemove(rootId, out var previous) && await StopRuntimeAsync(previous).ConfigureAwait(false) is { } problem)
        {
            LifecycleLog?.Invoke($"root {rootId} {previous.Root.Binding.Path}: {problem}");
        }

        _unstarted.TryRemove(rootId, out _);
        var root = _lifecycle.Rebind(rootId, binding, epoch);
        await TryStartRootAsync(root, cancellationToken).ConfigureAwait(false);
        return root;
    }

    /// <summary>The roots registered here, running or waiting to be started, for scheduling.</summary>
    public IReadOnlyList<int> RootIds() => [.. _roots.Keys.Concat(_unstarted.Keys).Distinct().Order()];

    /// <summary>
    /// Runs one pass over every root, or over the roots <paramref name="include"/> selects, and returns each root's state
    /// afterwards, in the order of their identifiers.
    /// </summary>
    /// <remarks>
    /// The roots are passed side by side, each with its own engine and state, so a root that is slow, stalled or failing
    /// never holds another back. Their transfers draw on one account-wide budget, in which every root may always run
    /// one, so passing them together never multiplies the account's transfers by its roots. The pass's token reaches
    /// each root's reading of remote changes, so a stop cancels that reading as it cancels the engine.
    /// </remarks>
    public async Task<IReadOnlyList<RootStatus>> PassAsync(int maxEnginePasses, CancellationToken cancellationToken, Func<int, bool>? include = null)
    {
        var statuses = new List<RootStatus>();
        await ReopenFaultedRootsAsync(include, cancellationToken).ConfigureAwait(false);
        await _passing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var root in _registry.Roots().Where(root => _unstarted.ContainsKey(root.Id) && (include?.Invoke(root.Id) ?? true)))
            {
                await TryStartRootAsync(root, cancellationToken).ConfigureAwait(false);
                if (_unstarted.TryGetValue(root.Id, out var reason))
                {
                    var unstarted = new RootStatus(root.Id, root.Binding.Path, RootState.Failed, $"Couldn't start syncing this folder. Sync will try again: {reason}", [], [], _journal.Operations.Generation(root.Id));
                    _latest[root.Id] = unstarted;
                    statuses.Add(unstarted);
                }
            }

            var passes = _roots.Values
                .Where(runtime => include?.Invoke(runtime.Root.Id) ?? true)
                .OrderBy(runtime => runtime.Root.Id)
                .Select(runtime => Task.Run(() => PassOneAsync(runtime, maxEnginePasses, cancellationToken), cancellationToken))
                .ToArray();
            foreach (var status in await Task.WhenAll(passes).ConfigureAwait(false))
            {
                if (status is not null)
                {
                    statuses.Add(status);
                }
            }
        }
        finally
        {
            _passing.Release();
        }

        return [.. statuses.OrderBy(status => status.RootId)];
    }

    /// <summary>Passes one root, settling its reconcile requests from the state it reaches; null when a stop came first.</summary>
    /// <remarks>
    /// The pass holds the root's step gate, so a step of the root's walk never runs beside it: the pass waits for a step in
    /// flight, which lists one folder at most, and the walk passes the root over until the pass ends.
    /// </remarks>
    private async Task<RootStatus?> PassOneAsync(RootRuntime runtime, int maxEnginePasses, CancellationToken cancellationToken)
    {
        if (_stopRequested)
        {
            return null;
        }

        await runtime.StepGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PassHeldAsync(runtime, maxEnginePasses, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            runtime.StepGate.Release();
        }
    }

    private async Task<RootStatus?> PassHeldAsync(RootRuntime runtime, int maxEnginePasses, CancellationToken cancellationToken)
    {
        // Every layer that reads Proton for the feed takes the pass's token. At a stop the engine stops waiting for its
        // reading of the feed without ending it, so a read Proton leaves hanging would otherwise run on into the
        // shutdown, still able to write to the journal, until the request times out.
        ICancellableEventSource?[] events = [runtime.Remote.Events as ICancellableEventSource, runtime.Guard, runtime.Filter];
        foreach (var source in events)
        {
            source?.UseCancellation(cancellationToken);
        }

        var began = Time.GetUtcNow();
        _passStarted[runtime.Root.Id] = began;
        using var attributed = WorkLedger.Attribute(runtime.Work);
        var workBefore = runtime.Work.Snapshot();
        try
        {
            var reconciling = BeginReconciliations(runtime);
            RootStatus status;
            DateTimeOffset ended;
            try
            {
                status = await PassRootAsync(runtime, maxEnginePasses, cancellationToken).ConfigureAwait(false);

                // The settled time lives in an engine store, so reading and writing it can fail as the pass's work can.
                _ = runtime.LastSettledAt;
                ended = Time.GetUtcNow();
                if (status.State == RootState.UpToDate)
                {
                    runtime.Settled(ended);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                // A fault in the driver's own work around the engine's runs belongs to this root alone. Escaping, it would
                // end every root's pass and the service with them, and the root would meet it again after every restart.
                status = Status(runtime, RootState.Failed, $"Sync stopped after an error. It will try again after a short wait: {exception.Message}");
                ended = Time.GetUtcNow();
            }

            SettleReconciliations(reconciling, status);
            status = status with { PassEndedAt = ended, LastSettledAt = runtime.LastSettledAt };
            _latest[status.RootId] = status;
            runtime.LastPassBegan = began;
            return status;
        }
        finally
        {
            runtime.LastPassWork = WorkCounters.Between(workBefore, runtime.Work.Snapshot());
            _passStarted.TryRemove(runtime.Root.Id, out _);
            foreach (var source in events)
            {
                source?.UseCancellation(CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Admits a request durably and applies it. Pause, resume, cancel and the recovery actions take effect at admission;
    /// a reconcile is carried out by the root's next passes and settles from the state they reach. A request already
    /// admitted under the same key returns its operation as it stands and is not applied again.
    /// </summary>
    /// <param name="kind">The operation: pause, resume, reconcile, cancel, export_recovery, discard_recovery or resolve_conflict.</param>
    /// <param name="rootId">The running root the operation is for.</param>
    /// <param name="idempotencyKey">The key the request is admitted under once.</param>
    /// <param name="payload">The request's arguments in canonical form, which the operation is applied from.</param>
    /// <param name="caller">The label of whoever asked, kept with the operation, or null.</param>
    /// <param name="expectedGeneration">The root's generation the caller expects, refused when the root has moved past it; null admits at any.</param>
    /// <exception cref="AdmissionRefusedException">
    /// The operation is none of those, the root is not running, the key belongs to another request, the key or caller
    /// label is too long, a reconcile finds as many operations waiting as the journal admits, or the generation is stale.
    /// </exception>
    public OperationRecord Admit(string kind, int rootId, string idempotencyKey, string payload, string? caller, long? expectedGeneration)
    {
        if (kind is not ("pause" or "resume" or "reconcile" or "cancel" or "export_recovery" or "discard_recovery" or "resolve_conflict"))
        {
            throw new AdmissionRefusedException("unknown_operation", $"There is no admitted operation named {kind}");
        }

        if (!_roots.ContainsKey(rootId))
        {
            throw new AdmissionRefusedException("unknown_root", $"No running synced folder has the number {rootId}");
        }

        // Admission and application happen as one step, so the order operations take effect is the order of their
        // generations, whichever caller arrives first.
        _admissions.Wait();
        try
        {
            var admission = _journal.Operations.Admit(kind, rootId, idempotencyKey, payload, caller, expectedGeneration, Time.GetUtcNow());
            if (admission.IsNew)
            {
                Apply(admission.Operation, payload);
            }

            return _journal.Operations.Find(admission.Operation.OperationId)!;
        }
        finally
        {
            _admissions.Release();
        }
    }

    /// <summary>
    /// The plan for binding a root to the storage at a path: the facts a commit will check again, and their digest. Every
    /// rule an addition applies applies here too, so a rebinding is refused at its plan for storage in the client's own
    /// state, storage overlapping another root, and a folder beyond the supported size or the user's watch limit. Planning
    /// changes nothing.
    /// </summary>
    /// <exception cref="RootRegistrationException">The path cannot be bound, or the binding would be refused.</exception>
    public (System.Text.Json.Nodes.JsonObject Plan, string Digest) PlanRebind(int rootId, string path) => PlanRebind(rootId, Bind(path));

    /// <summary>The plan for binding a root to storage already probed, so a commit binds exactly the facts it checked.</summary>
    private (System.Text.Json.Nodes.JsonObject Plan, string Digest) PlanRebind(int rootId, LocalRootBinding binding)
    {
        var root = _registry.Roots().SingleOrDefault(candidate => candidate.Id == rootId) ?? throw new RootRegistrationException($"No synced folder has the number {rootId}");
        _lifecycle.RefuseTheStateDirectory(binding.Path);
        _registry.RefuseOverlap(binding, exceptRootId: rootId);
        RefuseBeyondItsLimits(binding.Path, rootId);
        var plan = new System.Text.Json.Nodes.JsonObject
        {
            ["root_id"] = rootId,
            ["current_path"] = root.Binding.Path,
            ["current_epoch"] = root.Epoch,
            ["generation"] = _journal.Operations.Generation(rootId),
            ["path"] = binding.Path,
            ["file_system_id"] = binding.FileSystemId.ToString(CultureInfo.InvariantCulture),
            ["root_node_id"] = binding.RootNodeId,
        };
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(plan.ToJsonString())));
        return (plan, digest);
    }

    /// <summary>
    /// Commits a planned rebinding: every fact in the plan is checked again, and a plan whose facts have changed fails
    /// without changing anything. The rebinding waits for any pass under way, and binds the storage that plan was made
    /// from rather than probing the path again, so storage swapped in at the path while it waits is never bound; every
    /// pass proves the root against those facts, and refuses storage that is not theirs.
    /// </summary>
    public async Task<OperationRecord> AdmitRebindAsync(int rootId, string idempotencyKey, string payload, string? caller, string path, string planDigest, CancellationToken cancellationToken)
    {
        if (!_roots.ContainsKey(rootId))
        {
            throw new AdmissionRefusedException("unknown_root", $"No running synced folder has the number {rootId}");
        }

        await _admissions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var admission = _journal.Operations.Admit("rebind", rootId, idempotencyKey, payload, caller, expectedGeneration: null, Time.GetUtcNow());
            if (!admission.IsNew)
            {
                return admission.Operation;
            }

            var at = Time.GetUtcNow();
            string? current;
            LocalRootBinding binding;
            try
            {
                // The plan was made at the generation before this admission.
                binding = Bind(path);
                var (plan, _) = PlanRebind(rootId, binding);
                plan["generation"] = admission.Operation.Generation - 1;
                current = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(plan.ToJsonString())));
            }
            catch (RootRegistrationException exception)
            {
                _journal.Operations.SetState(admission.Operation.OperationId, OperationState.Failed, $"stale_plan: Couldn't change the sync location: {exception.Message}", at);
                return _journal.Operations.Find(admission.Operation.OperationId)!;
            }

            if (current != planDigest)
            {
                _journal.Operations.SetState(admission.Operation.OperationId, OperationState.Failed, "stale_plan: Something changed while you were confirming. Set the sync location again", at);
                return _journal.Operations.Find(admission.Operation.OperationId)!;
            }

            await _passing.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var rebound = await RebindAsync(rootId, binding, cancellationToken, admission.Operation.OperationId).ConfigureAwait(false);
                EndSuppressionsOutsideMappings();
                _journal.Operations.SetState(admission.Operation.OperationId, OperationState.Completed, $"Changed the sync location to {rebound.Binding.Path} (setup {rebound.Epoch}). The old sync data was set aside. Sync is checking the new location", Time.GetUtcNow());
            }
            catch (RootRegistrationException exception)
            {
                _journal.Operations.SetState(admission.Operation.OperationId, OperationState.Failed, $"refused: Couldn't change the sync location: {exception.Message}", Time.GetUtcNow());
            }
            finally
            {
                _passing.Release();
            }

            return _journal.Operations.Find(admission.Operation.OperationId)!;
        }
        finally
        {
            _admissions.Release();
        }
    }

    /// <summary>
    /// Applies one admitted operation and settles its record whatever its arguments hold: arguments of the wrong shape
    /// fail the operation as invalid, so no record admitted by any caller can stay accepted and be met again at every
    /// start. A reconcile is left for the next pass.
    /// </summary>
    private void Apply(OperationRecord operation, string payload)
    {
        var at = Time.GetUtcNow();
        try
        {
            var args = System.Text.Json.Nodes.JsonNode.Parse(payload) as System.Text.Json.Nodes.JsonObject ?? [];
            ApplyRecoveryAction(operation, args, at);
            ApplyControl(operation, args, at);
        }
        catch (RecoveryActionException exception)
        {
            _journal.Operations.SetState(operation.OperationId, OperationState.Failed, $"{exception.Code}: {exception.Message}", at);
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or System.Text.Json.JsonException)
        {
            _journal.Operations.SetState(operation.OperationId, OperationState.Failed, $"invalid_arguments: Couldn't read this request's arguments ({exception.Message})", at);
        }
    }

    /// <summary>Carries out a pause, resume or cancel from its arguments; every other kind is left to the caller.</summary>
    private void ApplyControl(OperationRecord operation, System.Text.Json.Nodes.JsonObject args, DateTimeOffset at)
    {
        switch (operation.Kind)
        {
            case "pause":
                DateTimeOffset? until = null;
                if (args["until"] is System.Text.Json.Nodes.JsonValue untilValue)
                {
                    if (!untilValue.TryGetValue<string>(out var untilText)
                        || !StatesItsOffset(untilText)
                        || !DateTimeOffset.TryParse(untilText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                        || parsed <= at)
                    {
                        _journal.Operations.SetState(operation.OperationId, OperationState.Failed, "invalid_until: The pause end time must be in the future and include a time zone. The folder wasn't paused", at);
                        break;
                    }

                    until = parsed;
                }

                SetPaused(operation.RootId, paused: true, until);
                _journal.Operations.SetState(
                    operation.OperationId,
                    OperationState.Completed,
                    until is { } end
                        ? $"Sync paused until {end.ToUniversalTime():O}. No further changes will be sent or written for this folder until then. Changes already made were kept"
                        : "Sync paused. No further changes will be sent or written for this folder. Changes already made were kept",
                    at);
                break;

            case "resume":
                SetPaused(operation.RootId, paused: false);
                _journal.Operations.SetState(operation.OperationId, OperationState.Completed, "Sync resumed. The folder will sync once its drive has been checked", at);
                break;

            case "cancel":
                var targetOperationId = OptionalString(args, "operation_id");
                var target = targetOperationId is null ? null : _journal.Operations.Find(targetOperationId);
                if (target is null || target.RootId != operation.RootId)
                {
                    _journal.Operations.SetState(operation.OperationId, OperationState.Failed, "Couldn't find that request for this synced folder", at);
                }
                else if (target.State is OperationState.Accepted or OperationState.Running or OperationState.Blocked)
                {
                    _journal.Operations.SetState(target.OperationId, OperationState.Cancelled, "Request cancelled. Changes already made were kept; nothing was undone", at);
                    _journal.Operations.SetState(operation.OperationId, OperationState.Completed, $"Cancelled request {target.OperationId}", at);
                }
                else
                {
                    _journal.Operations.SetState(operation.OperationId, OperationState.Completed, $"Request {target.OperationId} has already reached {target.State}. Nothing was cancelled", at);
                }

                break;
        }
    }

    /// <summary>
    /// Applies pause, resume and cancel requests admitted before a stop and never applied, and marks a Trash recovery
    /// operation cut short by the stop as failed.
    /// </summary>
    private void ApplyAdmitted()
    {
        _admissions.Wait();
        try
        {
            ApplyAdmittedLocked();
        }
        finally
        {
            _admissions.Release();
        }
    }

    private void ApplyAdmittedLocked()
    {
        foreach (var operation in _journal.Operations.Open().Where(operation => operation.State == OperationState.Accepted && operation.Kind is not ("reconcile" or "rebind")))
        {
            if (!_roots.ContainsKey(operation.RootId))
            {
                continue;
            }

            if (TrashRecoveryKinds.Contains(operation.Kind))
            {
                FailInterruptedTrashRecovery(operation);
                continue;
            }

            // Each record is settled on its own: one that cannot be carried out fails with its reason, and the start and
            // every other record go on.
            try
            {
                Apply(operation, _journal.Operations.Payload(operation.OperationId) ?? "{}");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                _journal.Operations.SetState(operation.OperationId, OperationState.Failed, $"failed: Couldn't carry out the request: {exception.Message}", Time.GetUtcNow());
            }
        }
    }

    /// <summary>
    /// Carries out an export, discard or conflict resolution from its arguments; every other kind is left to the caller.
    /// </summary>
    /// <exception cref="RecoveryActionException">The action was refused or failed; its code says why.</exception>
    private void ApplyRecoveryAction(OperationRecord operation, System.Text.Json.Nodes.JsonObject args, DateTimeOffset at)
    {
        var local = _roots[operation.RootId].Local;
        switch (operation.Kind)
        {
            case "export_recovery":
                var export = local.Recoveries.Export(Required(args, "entry_id"), Required(args, "destination"), _registry.Roots().Select(root => root.Binding.Path));
                _journal.Operations.SetState(operation.OperationId, OperationState.Completed, System.Text.Json.JsonSerializer.Serialize(new { export.Path, export.Files, export.Bytes, export.Skipped }), at);
                break;

            case "discard_recovery":
                var entryId = Required(args, "entry_id");
                var discarded = local.Recoveries.Files(entryId);
                local.Recoveries.Discard(entryId, Required(args, "original_path"));
                _journal.Retirements.Forget(operation.RootId, WithNoNameLeft(discarded, discarded.Select(file => file.ObjectId)));
                foreach (var conflict in _journal.Conflicts.Open(operation.RootId).Where(conflict => conflict.Kind == DeletionGuard.ConflictKind && EntryOf(conflict.RecoveryPath) == entryId))
                {
                    _journal.Conflicts.Decide(conflict.Id, "discarded");
                }

                _journal.Operations.SetState(operation.OperationId, OperationState.Completed, $"Permanently discarded kept copy {entryId}", at);
                break;

            case "resolve_conflict":
                var conflictId = OptionalLong(args, "conflict_id") ?? throw new RecoveryActionException("invalid_arguments", "conflict_id is required");
                var open = _journal.Conflicts.Open(operation.RootId).SingleOrDefault(conflict => conflict.Id == conflictId)
                    ?? throw new RecoveryActionException("stale_target", "This conflict is no longer open. It may already have been resolved");
                var action = $"resolve_conflict:{OptionalString(args, "action")}";

                // A record made before conflicts listed their actions accepts the one its kind always accepted.
                var accepted = open.Actions.Count > 0
                    ? open.Actions
                    : [open.Kind == LocalCommitReceipts.EditConflictKind ? ConflictActions.KeepBoth : ConflictActions.Restore];
                if (!accepted.Contains(action, StringComparer.Ordinal))
                {
                    throw new RecoveryActionException("invalid_arguments", $"Choose one of the actions available for this conflict: {string.Join(", ", accepted)}");
                }

                if (action == ConflictActions.KeepBoth)
                {
                    _journal.Conflicts.Decide(open.Id, "kept both");
                    _journal.Operations.SetState(operation.OperationId, OperationState.Completed, $"Both versions were kept: {open.OriginalPath} and {open.RecoveryPath}", at);
                    break;
                }

                var restored = local.Recoveries.Restore(EntryOf(open.RecoveryPath), OptionalString(args, "target") ?? open.OriginalPath);
                _journal.Conflicts.Decide(open.Id, $"restored to {restored}");
                _journal.Operations.SetState(operation.OperationId, OperationState.Completed, $"Restored to {restored}. It will sync as a new item", at);
                break;
        }
    }

    private static string Required(System.Text.Json.Nodes.JsonObject args, string name) =>
        OptionalString(args, name) is { Length: > 0 } value ? value : throw new RecoveryActionException("invalid_arguments", $"{name} is required");

    /// <summary>A string argument, or null when it is absent or null; a value of any other JSON type is refused as invalid.</summary>
    private static string? OptionalString(System.Text.Json.Nodes.JsonObject args, string name) => args[name] switch
    {
        null => null,
        System.Text.Json.Nodes.JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => throw new RecoveryActionException("invalid_arguments", $"{name} must be a string"),
    };

    /// <summary>A whole-number argument, or null when it is absent or null; a value of any other JSON type is refused as invalid.</summary>
    private static long? OptionalLong(System.Text.Json.Nodes.JsonObject args, string name) => args[name] switch
    {
        null => null,
        System.Text.Json.Nodes.JsonValue value when value.TryGetValue<long>(out var number) => number,
        _ => throw new RecoveryActionException("invalid_arguments", $"{name} must be a whole number"),
    };

    /// <summary>The entry identity in a recovery path of the form area/entries/entry/name.</summary>
    private static string EntryOf(string recoveryPath) => recoveryPath.Split('/') is [_, _, var entry, ..] ? entry : string.Empty;

    /// <summary>The decision recorded for a conflict whose kept copy is gone, so the record says why it closed.</summary>
    internal const string KeptCopyGone = "settled: the kept copy is no longer where it was kept";

    /// <summary>
    /// Settles the root's open conflicts whose kept copy is no longer where the conflict kept it: a name-clash or
    /// delete-conflict copy someone deleted or renamed in the folder, or a recovery entry no longer in the recovery area.
    /// Such a conflict has nothing left for any of its actions to act on. The look stops at a root or recovery area that
    /// cannot be read, since an absence it cannot see is not an absence.
    /// </summary>
    private void SettleConflictsWithoutTheirCopy(RootRuntime runtime)
    {
        foreach (var conflict in _journal.Conflicts.Open(runtime.Root.Id))
        {
            bool kept;
            try
            {
                kept = conflict.RecoveryPath.StartsWith(RecoveryArea.FolderName + "/", StringComparison.Ordinal)
                    ? runtime.Local.Recoveries.Holds(EntryOf(conflict.RecoveryPath))
                    : runtime.Local.Holds(conflict.RecoveryPath);
            }
            catch (FileSystemClientException<long>)
            {
                return;
            }

            if (!kept)
            {
                _journal.Conflicts.Decide(conflict.Id, KeptCopyGone);
            }
        }
    }

    /// <summary>Whether this client removed a remote node of the root in its current epoch, by the record it writes before sending a removal.</summary>
    private Func<string, bool> RemovedByClient(RegisteredRoot root) => remoteId => _journal.Suppressions.IsActive(root.Id, root.Epoch, remoteId);

    /// <summary>
    /// Marks a root's open reconcile requests as running and asks for the whole root to be read again on both sides and
    /// counted again. Only a request newly running asks for the remote whole read, so a reconcile still running from an
    /// earlier pass does not ask for another each pass.
    /// </summary>
    private List<OperationRecord> BeginReconciliations(RootRuntime runtime)
    {
        var reconciling = _journal.Operations.Open().Where(operation => operation.Kind == "reconcile" && operation.RootId == runtime.Root.Id).ToList();
        var starting = reconciling.Where(operation => operation.State != OperationState.Running).ToList();
        foreach (var operation in starting)
        {
            _journal.Operations.SetState(operation.OperationId, OperationState.Running, null, Time.GetUtcNow());
        }

        if (starting.Count > 0)
        {
            (runtime.Remote.Events as IRemoteWholeRead)?.RequestWholeRead(WholeReadCause.Reconcile);
        }

        if (reconciling.Count > 0)
        {
            runtime.LocalEvents.RequestRescan();
            runtime.SizeCheckDue = true;
        }

        return reconciling;
    }

    /// <summary>
    /// Settles reconcile requests from the state their pass reached; one still pending stays running. The whole read a
    /// reconcile asks for is delivered at the start of the pass that marks it running, so the up to date state that
    /// completes it is reached after that read.
    /// </summary>
    private void SettleReconciliations(List<OperationRecord> reconciling, RootStatus status)
    {
        foreach (var operation in reconciling)
        {
            if (_journal.Operations.Find(operation.OperationId)?.State is not (OperationState.Running or OperationState.Accepted or OperationState.Blocked))
            {
                continue;
            }

            var (state, result) = status.State switch
            {
                RootState.UpToDate => (OperationState.Completed, "All files were checked again. This folder is up to date"),
                RootState.Pending => (OperationState.Running, (string?)null),
                RootState.Paused => (OperationState.Blocked, "This folder is paused"),
                RootState.Failed => (OperationState.Failed, status.Reason),
                RootState.SignedOut or RootState.RemoteUnreachable or RootState.ChangesRefused or RootState.BeyondSupportedSize => (OperationState.Blocked, status.Reason),
                _ => (OperationState.Blocked, status.Reason ?? "Sync couldn't check this folder's drive"),
            };
            _journal.Operations.SetState(operation.OperationId, state, result, Time.GetUtcNow());
        }
    }

    /// <summary>
    /// Every registered root's status as its latest pass left it, read without running anything, for inspection from any
    /// thread, with the start of the pass running now for a root that is being passed, and for a running root when a local
    /// change was first found waiting unread and the whole read of its remote folder under way. A root whose start is
    /// running is reported starting with the step it has reached. A root not yet passed since the service started is
    /// reported pending, never left out, because its first pass may run for hours over a large tree and a root missing from
    /// status cannot be told from one that is not registered.
    /// </summary>
    public IReadOnlyList<RootStatus> LatestStatuses() =>
        [.. _registry.Roots()
            .Select(root => _starting.TryGetValue(root.Id, out var step)
                ? new RootStatus(root.Id, root.Binding.Path, RootState.Starting, $"Starting: {step}", [], [], _journal.Operations.Generation(root.Id))
                : _latest.TryGetValue(root.Id, out var status)
                ? status
                : new RootStatus(root.Id, root.Binding.Path, RootState.Pending, NotYetPassed, [], [], _journal.Operations.Generation(root.Id)))
            .Select(status => _passStarted.TryGetValue(status.RootId, out var since) ? status with { PassingSince = since } : status)
            .Select(status => _roots.TryGetValue(status.RootId, out var runtime) ? WithLiveState(status, runtime) : status)];

    /// <summary>
    /// A running root's status with what a pass changes while it runs, read without waiting on the pass or on any engine
    /// store: its oldest waiting local change, and its whole read under way with the listings made since and the end the
    /// rate so far gives.
    /// </summary>
    private RootStatus WithLiveState(RootStatus status, RootRuntime runtime)
    {
        var reads = (runtime.Remote.Events as IRemoteWholeRead)?.WholeReads;
        WholeReadStatus? read = null;
        if (reads?.UnderWay is { } underWay)
        {
            var listed = Math.Max(0, runtime.Work.Snapshot().GetValueOrDefault(WorkKind.RemoteListings) - runtime.ReadListingsBase);
            var known = runtime.FoldersKnown;
            DateTimeOffset? end = listed > 0 && known > listed
                ? underWay.BeganAt + ((Time.GetUtcNow() - underWay.BeganAt) * ((double)known.Value / listed))
                : null;
            read = new WholeReadStatus(underWay.Causes, underWay.BeganAt, listed, known, end);
        }

        var (verifier, placeWalkDue) = VerifierStatusOf(runtime);
        return status with
        {
            LocalChangesWaitingSince = runtime.LocalEvents.WaitingSince,
            WholeRead = read,
            VerifierWalkDue = reads?.WalkDue == true || placeWalkDue,
            Verifier = verifier,
        };
    }

    /// <summary>
    /// A running root's verifier as status shows it, with whether its place holds a fresh walk due: where its walk stands,
    /// read in one hold of the place's lock; the reason it has no verifier; the reason its place could not be read; or
    /// null when its place closed as status read it.
    /// </summary>
    private static (VerifierStatus? Status, bool WalkDue) VerifierStatusOf(RootRuntime runtime)
    {
        if (runtime.Verifier is not { } verifier)
        {
            return (runtime.VerifierProblem is { } problem ? new VerifierStatus(problem) : null, false);
        }

        VerifierPlaceState? state;
        try
        {
            state = verifier.Place.State();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A place that is corrupt in a way its open-time checks pass, as a row naming no reason, shows on its own root's
            // verifier rather than failing every root's status.
            return (new VerifierStatus($"Couldn't read the saved background-check progress: {exception.Message}"), false);
        }

        return (state is null ? null : new VerifierStatus(
            Problem: null,
            state.BeganAt,
            state.FinishedAt,
            state.LastFinishedAt,
            state.Listed,
            state.Remaining,
            runtime.FoldersKnown,
            [.. state.Reasons.OrderBy(pair => pair.Key).Select(pair => new VerifierReasonCount(pair.Key, pair.Value))],
            state.StandingGaps,
            state.Candidates,
            state.HandedOver), state?.WalkDue == true);
    }

    /// <summary>
    /// The work each started root's passes have done, in total since it started and in its last completed pass, counted
    /// where the work crosses the client's own boundaries; read without running anything.
    /// </summary>
    public IReadOnlyList<RootWork> Work() =>
        [.. _roots.Values.OrderBy(runtime => runtime.Root.Id).Select(runtime => new RootWork(runtime.Root.Id, runtime.Work.Snapshot(), runtime.LastPassWork))];

    /// <summary>The registry of roots, for inspection.</summary>
    public RootRegistry Registry => _registry;

    /// <summary>
    /// Gets whether a root that is running has local changes its watcher has not yet reported to the engine. Only a root
    /// whose latest pass left it up to date or pending counts: a paused root waits for its resume, and a root refused for
    /// its storage, its watches or its remote folder is tried again on the service's own interval, never on every change.
    /// </summary>
    public bool LocalChangesPending =>
        _roots.Values.Any(runtime => !runtime.Paused
            && _latest.TryGetValue(runtime.Root.Id, out var status)
            && status.State is RootState.UpToDate or RootState.Pending
            && runtime.LocalEvents.HasPendingChanges);

    /// <summary>Gets whether an admitted reconcile is waiting for the passes that carry it out.</summary>
    public bool ReconcileRequested =>
        _journal.Operations.Open().Any(operation => operation.Kind == "reconcile" && operation.State == OperationState.Accepted);

    /// <summary>
    /// Asks every run to end before its next engine pass, as a service stopping does: transfers already under way finish
    /// and nothing new is started, and the roots not yet passed are left for the next start.
    /// </summary>
    public void RequestStop() => _stopRequested = true;

    /// <summary>
    /// Asks every root to read its local tree whole at its next pass, so a change no event reported, such as a write
    /// through a memory mapping, which raises none, is found by the status change time it moved.
    /// </summary>
    public void RequestLocalVerification()
    {
        foreach (var runtime in _roots.Values)
        {
            runtime.LocalEvents.RequestRescan();
            runtime.SizeCheckDue = true;
            runtime.FoldersCountDue = true;
        }
    }

    /// <summary>
    /// Ends every suppression no filter can read again: those of roots no longer registered, and those of a root's earlier
    /// epochs, since each filter reads only its root's current one. Ended, they are deleted by compaction like any other.
    /// </summary>
    private void EndSuppressionsOutsideMappings() =>
        _journal.Suppressions.EndOutside([.. _registry.Roots().Select(root => (root.Id, root.Epoch))], "its root's mapping ended", Time.GetUtcNow());

    /// <summary>Pauses a root: no pass runs for it and its remote removals are refused until it is resumed.</summary>
    public void Pause(int rootId) => SetPaused(rootId, paused: true);

    public void Resume(int rootId) => SetPaused(rootId, paused: false);

    /// <summary>The local client of a root, for status and recovery.</summary>
    public LinuxFileSystemClient LocalClient(int rootId) => _roots[rootId].Local;

    /// <summary>
    /// Stops every root's engine and closes the journal once nothing of the driver's is running: a pass is asked to end
    /// before its next engine pass, and any admission, change of roots or pass under way is waited for, in the order
    /// every caller takes the two locks. Proton's agent waits for its synchronisation to finish before it disconnects for
    /// the same reason: an engine database closed under a running pass races that pass's open transaction. The locks stay
    /// held, so a request that arrives afterwards waits until its own token ends it, and a second disposal returns at once.
    /// Every root is released, and the journal closed, whatever one root's stop meets; a root that did not stop cleanly is
    /// reported to <see cref="LifecycleLog"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_waitingCheck is { } waitingCheck)
        {
            await waitingCheck.DisposeAsync().ConfigureAwait(false);
        }

        RequestStop();
        await _admissions.WaitAsync().ConfigureAwait(false);
        await _passing.WaitAsync().ConfigureAwait(false);
        foreach (var runtime in _roots.Values)
        {
            if (await StopRuntimeAsync(runtime).ConfigureAwait(false) is { } problem)
            {
                LifecycleLog?.Invoke($"root {runtime.Root.Id} {runtime.Root.Binding.Path}: {problem}");
            }
        }

        _roots.Clear();
        _journal.Dispose();
    }

    private static RootState StateFor(RootCheck check) => check switch
    {
        RootCheck.Missing => RootState.SourceUnavailable,
        RootCheck.Changed => RootState.StorageChanged,
        RootCheck.Ambiguous => RootState.StorageAmbiguous,
        _ => RootState.Unreadable,
    };

    /// <summary>A root check that stops a root, in the words a person reads; every other result reads as unreadable, as in <see cref="StateFor"/>.</summary>
    private static string Explained(RootCheck check) => check switch
    {
        RootCheck.Missing => "The synced folder or a folder above it is missing",
        RootCheck.Changed => "The synced folder is on a different drive or has been replaced",
        RootCheck.Ambiguous => "Another mounted drive has the same identifier. Sync can't tell them apart",
        _ => "The synced folder couldn't be read, so its drive couldn't be checked",
    };

    /// <summary>A count in the words a person reads, with the noun's singular for one and its plural otherwise.</summary>
    private static string Counted(long count, string one, string many) =>
        count == 1 ? $"1 {one}" : string.Create(CultureInfo.InvariantCulture, $"{count} {many}");

    private async Task<RootStatus> PassRootAsync(RootRuntime runtime, int maxEnginePasses, CancellationToken cancellationToken)
    {
        if (runtime.Pause is { Until: { } until } && until <= Time.GetUtcNow())
        {
            // The pause ends at the time the person gave it, recorded with the pause, so the root resumes here.
            SetPaused(runtime.Root.Id, paused: false);
        }

        if (runtime.Pause is { } pause)
        {
            return Status(runtime, RootState.Paused, pause.Until is { } end ? $"Paused until {end.ToUniversalTime():O}" : null);
        }

        if (runtime.Remote.Session?.Ended is { } ended)
        {
            return Status(runtime, RootState.SignedOut, ended);
        }

        // Proton answers a node this account can no longer reach as one that does not exist, so a root whose remote folder
        // is out of reach runs no pass at all: nothing beneath it is ever taken for deleted.
        var linkFailures = runtime.Remote.Link?.Failures ?? 0;
        var lookup = runtime.Remote.Inspector is { } inspector ? await inspector.RootAsync(cancellationToken).ConfigureAwait(false) : RemoteLookupKind.Live;
        if (lookup == RemoteLookupKind.Absent)
        {
            // Whatever changes while the folder is out of reach, and whatever an earlier reading lost, only a whole read of
            // both sides finds, so one is asked for now and made once the folder can be reached again.
            (runtime.Remote.Events as IRemoteWholeRead)?.RequestWholeRead(WholeReadCause.RemoteUnreachable);
            runtime.LocalEvents.RequestRescan();
            return Status(runtime, RootState.RemoteUnreachable, "This account can no longer access the Proton Drive folder. It may have been unshared or permanently deleted. Your local files were kept. Sync will wait until access returns, or you can remove the folder from sync.");
        }

        // A lookup that failed for want of the link ends the pass here, as a link failure in the run ends the run: every
        // request the run would make waits out the same dead link or the same refused certificate, each through the HTTP
        // pipeline's own retries, before the run could end. The count is the account's, shared by roots passed side by
        // side, so it ends this pass only when this root's own lookup could not read the folder.
        if (lookup == RemoteLookupKind.Unreadable && runtime.Remote.Link is { } link && link.Failures > linkFailures)
        {
            return Status(runtime, RootState.Pending, $"Couldn't reach Proton Drive. Nothing was synced. Sync will try again: {link.LastFailure}") with { Offline = true };
        }

        var check = runtime.Local.CheckRoot();
        var wasTrusted = runtime.Trusted;
        var remounted = check == RootCheck.MountChanged;
        runtime.Trusted = check is RootCheck.Verified or RootCheck.MountChanged;
        if (!runtime.Trusted)
        {
            return Status(runtime, StateFor(check), $"Sync stopped to protect your files. {Explained(check)}");
        }

        // The same registered storage reached through a new mount reconnects without a rebind, but nothing begun on the
        // earlier mount is carried on: requests were refused from the moment the mount changed, and the root is watched
        // and read again whole before anything continues.
        if (remounted || runtime.Local.PinnedMount is null)
        {
            try
            {
                runtime.Local.PinMount();
            }
            catch (Exception exception) when (exception is FileSystemClientException<long> or IOException)
            {
                runtime.Trusted = false;
                return Status(runtime, RootState.StorageChanged, "The sync drive changed again while it was being checked. Sync stopped to protect your files");
            }
        }

        if (remounted)
        {
            runtime.LocalEvents.RequestRebuild();
        }

        if (runtime.LocalRecoveryDue)
        {
            // The root started unproved, so what a stop left of its local writes is settled now, before anything reads it.
            runtime.Local.Recoveries.RestoreInterruptedReclaims();
            RecoverLocalWrites(runtime);
        }

        // From here the root is proved on its pinned mount; finding it otherwise again ends the pass.
        var storageRefusals = runtime.Local.StorageRefusals;

        if (runtime.LocalEvents.EnsureWatched() is { } unwatched)
        {
            return Status(runtime, RootState.Unwatchable, unwatched);
        }

        // A root is counted at its start, at each local verification and at each reconcile, never on an ordinary pass, so
        // a pass costs what its changes cost; between counts a root found beyond the limit stays refused without a count.
        // A count that fails leaves the next pass to count again. The supported number is the service's, shared with the
        // roots registered before this one.
        if (SupportedFiles is { } supported && runtime.SizeCheckDue)
        {
            var beside = FilesHeldBeside(runtime.Root.Id, earlierOnly: true, supported);
            var files = TreeCount.Of(runtime.Root.Binding.Path, supported, directoryLimit: null, cancellationToken).Files;
            runtime.CountedFiles = files;
            runtime.BeyondSupportedSize = files <= supported - beside ? null : beside == 0
                ? $"This folder has more than {supported} files, beyond the app's memory limit. Sync is waiting. Reduce the file count; sync will check it again"
                : $"This folder, plus {Counted(beside, "file", "files")} in folders added earlier, exceeds the {supported}-file memory limit. Sync is waiting. Reduce the total file count; sync will check it again";
            runtime.SizeCheckDue = false;
        }

        if (runtime.BeyondSupportedSize is { } beyond)
        {
            return Status(runtime, RootState.BeyondSupportedSize, beyond);
        }

        if (runtime.PendingAdoption)
        {
            try
            {
                await AdoptAsync(runtime, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is FileSystemClientException<string> or FileSystemClientException<long> or IOException or UnauthorizedAccessException)
            {
                return Status(runtime, RootState.Failed, $"Couldn't compare this folder with Proton Drive before the first sync. Nothing was synced. Sync will try again: {exception.Message}");
            }

            if (runtime.BeyondSupportedSize is { } adopted)
            {
                return Status(runtime, RootState.BeyondSupportedSize, adopted);
            }
        }

        // Watching covers changes only while the root is proved on one mount; a root proved again after a failed check or
        // a change of mount is re-read whole.
        if (!wasTrusted || remounted)
        {
            runtime.LocalEvents.RequestRescan();
        }

        // A whole read this pass delivers counts its listings from here. The folders it is to list are counted when a read is
        // asked for, and at the root's first pass, where a read a stop left asked for is found; no other pass counts them.
        if ((runtime.Remote.Events as IRemoteWholeRead)?.WholeReads is { UnderWay: null } reads)
        {
            runtime.ReadListingsBase = runtime.Work.Snapshot().GetValueOrDefault(WorkKind.RemoteListings);
            if (runtime.FoldersKnown is null || runtime.FoldersCountDue || reads.Pending.Count > 0)
            {
                runtime.FoldersKnown = runtime.Host.RemoteFolderCount();
                runtime.FoldersCountDue = false;
            }
        }

        var report = await RunAsync(runtime, maxEnginePasses, storageRefusals, cancellationToken).ConfigureAwait(false);

        // A session that ended during the pass failed whatever remote work remained; the root is signed out, not failed.
        if (runtime.Remote.Session?.Ended is { } endedDuring)
        {
            return Status(runtime, RootState.SignedOut, endedDuring);
        }

        if (report is { Failure: null, Quiescent: true } && _registry.AdoptionHolds(runtime.Root.Id).Count > 0)
        {
            // The first synchronisation has settled: every held file the engine downloaded onto was adopted or released,
            // and the engine attempted no download onto the rest, so they are released and uploaded as new files.
            runtime.Local.Adoption.ReleaseAll();
            _registry.ReleaseAdoptionHolds(runtime.Root.Id);
            runtime.StateNotice = null;
            runtime.LocalEvents.RequestRescan();
            report = await RunAsync(runtime, maxEnginePasses, storageRefusals, cancellationToken).ConfigureAwait(false);
        }

        // A deletion held for the engine's pairing of the local files it reaches is paired here, between runs, where the
        // engine's databases may be read, and guarded on the next run. Each round runs at least one engine pass, so the
        // rounds are bounded as the passes are.
        for (var round = 0; round < maxEnginePasses && report.Failure is null && !runtime.Paused && runtime.Local.StorageRefusals == storageRefusals
            && runtime.Guard is { AwaitsPairing: true } guard; round++)
        {
            DeletionGuardPairing?.Invoke(runtime.Root.Id);
            guard.Pair(
                identity => runtime.Host.RemoteIdentityOfLocal(identity, LocalCommitReceipts.LocalVolumeId),
                identity => runtime.Host.LocalIdentityOfRemote(identity, runtime.Remote.VolumeId));
            report = await RunAsync(runtime, maxEnginePasses, storageRefusals, cancellationToken).ConfigureAwait(false);
        }

        // A root found not to be its registered storage during the run ended it at once. It is reported as a check finds
        // it now, never as the run that was cut short left it; one proved again carries on as an ordinary pending pass.
        if (runtime.Local.StorageRefusals > storageRefusals && runtime.Local.CheckRoot() is var after and not RootCheck.Verified)
        {
            if (after == RootCheck.MountChanged)
            {
                return Status(runtime, RootState.Pending, "The sync drive was reconnected. Sync will check all files again before continuing");
            }

            runtime.Trusted = false;
            return Status(runtime, StateFor(after), $"Sync stopped partway to protect your files. {Explained(after)}");
        }

        if (report.Failure is not null)
        {
            return Status(runtime, RootState.Failed, report.Failure);
        }

        if (runtime.Host.Activity.Failures.Any(failure => failure.Side == "Remote" && failure.Code == FileSystemErrorCode.UnauthorizedAccess))
        {
            return Status(runtime, RootState.ChangesRefused, "You don't have permission to change this Proton Drive folder. Your local changes were kept and listed. Nothing was deleted on either side");
        }

        if (report.Quiescent)
        {
            runtime.Receipts.SettleHeld(
                runtime.Local.Receipts,
                path => runtime.Exclusions.Excludes(path, isDirectory: false),
                (identity, name) => runtime.Host.KnowsLocalObject(identity, LocalCommitReceipts.LocalVolumeId, name),
                identity => runtime.Host.RemoteIdentityOfLocal(identity, LocalCommitReceipts.LocalVolumeId));
        }

        // Commits the engine has recorded are marked after every pass, not only one that settled: a root that changes
        // without pause settles rarely, and every commit left unmarked is settled again, by reading Proton, at the next start.
        if (runtime.Attempts is { } attempts
            && await attempts.MarkSeenByEngineAsync(identity => runtime.Host.RemoteObject(identity, runtime.Remote.VolumeId), cancellationToken, RemovedByClient(runtime.Root)).ConfigureAwait(false))
        {
            // The engine holds a node Proton does not. Handed over by its identity, under the folder the engine holds it in
            // or the root's folder, the event source reads it from Proton as it reads a feed change and gives the engine its
            // deletion behind the deletion guard, which brings the root where a whole read of it would; a source that takes
            // no hand-over reads the root whole instead.
            var engineNodes = await runtime.Host.RemoteNodesAsync(attempts.UnconfirmedNodes, runtime.Remote.VolumeId).ConfigureAwait(false);
            var lost = attempts.UnconfirmedNodes.Select(id => new VerifierCandidate(id, engineNodes.GetValueOrDefault(id)?.ParentId ?? runtime.Remote.RootId, VerifierCandidateKind.InEngineOnly));
            if (!HandedOver(runtime, lost))
            {
                (runtime.Remote.Events as IRemoteWholeRead)?.RequestWholeRead(WholeReadCause.CommitNotHeld);
            }
        }

        // An object emptied from Trash sends no update that could end its suppression, so a settled pass sweeps the root's
        // suppressions at its start and after each walk of its remote folder finishes; a sweep that cannot read Proton waits
        // for the next.
        if (report.Quiescent && runtime.SuppressionSweepDue && runtime.Filter is { } filter
            && await filter.RetireGoneAsync(cancellationToken).ConfigureAwait(false))
        {
            runtime.SuppressionSweepDue = false;
        }

        if (report.Quiescent)
        {
            _journal.CompactSettled();
        }

        // An item the engine no longer holds can never succeed or be retried, so its failure is dropped after every pass
        // rather than reported until the root next settles.
        runtime.Host.Activity.ForgetUnheld(runtime.Host.HoldsNode);
        SettleConflictsWithoutTheirCopy(runtime);

        if (report.Quiescent && runtime.Attempts is { } attemptGuard
            && await attemptGuard.SettleAbandonedAsync(engineSettled: runtime.Host.Activity.Failures.Count == 0, cancellationToken).ConfigureAwait(false) is { Count: > 0 } released)
        {
            // A released node's creation was held back from the feed. Handed over by its identity, under the folder it was
            // created in, the event source gives the engine the entry a feed change about it would, which shows it to the
            // engine as a whole read of the root would; a source that takes no hand-over reads the root whole instead. The
            // source holds it in memory until its next reading and the attempt is settled already, so it is recorded in the
            // verifier's place too, whose reading after the next pass confirms it or hands it over again. A root without a
            // verifier, or whose place cannot take it, has the hand-over in memory alone.
            if (!HandedOver(runtime, released))
            {
                (runtime.Remote.Events as IRemoteWholeRead)?.RequestWholeRead(WholeReadCause.CreatesReleased);
            }

            try
            {
                runtime.Verifier?.Place.Found(released);
            }
            catch (Microsoft.Data.Sqlite.SqliteException exception)
            {
                LifecycleLog?.Invoke($"root {runtime.Root.Id} {runtime.Root.Binding.Path}: the created files released to the engine's view could not be kept for the verifier's reading: {exception.Message}");
            }
        }

        // Remote changes that could not be read are work outstanding, whatever the passes found.
        if (runtime.Remote.Events is IEventSourceStatus { Problem: { } problem } && !runtime.Paused)
        {
            return Status(runtime, RootState.Pending, problem);
        }

        // A held web deletion is work outstanding even when no pass found anything else to do.
        if (runtime.Guard is { HeldBatches: > 0 } && !runtime.Paused)
        {
            return Status(runtime, RootState.Pending, "Checking a deletion from Proton Drive and the local files it affects before applying it");
        }

        // So is a change held because Proton could not be read to check it against this client's own removals and creates:
        // nothing Proton reported after it reaches the engine until it is checked.
        if (runtime.Filter is { HeldBatches: > 0 } && !runtime.Paused)
        {
            return Status(runtime, RootState.Pending, "Waiting to check a change in Proton Drive against files this app created or removed");
        }

        // So is a new file the watcher holds while its writer forms it: it is not on Proton yet, whatever the passes found.
        if (runtime.LocalEvents.HeldCount is var held and > 0 && !runtime.Paused)
        {
            return Status(runtime, RootState.Pending, string.Create(CultureInfo.InvariantCulture, $"Waiting while {held} new {(held == 1 ? "file is" : "files are")} being written. Each will sync when the app writing it closes it, or after one minute at the latest (one hour for an editor's temporary save file)"));
        }

        if (runtime.Paused)
        {
            return Status(runtime, RootState.Paused, reason: null);
        }

        if (report.Quiescent)
        {
            return Status(runtime, RootState.UpToDate, reason: null);
        }

        // A rebuilt state's notice stays in front until the first synchronisation settles, as it does on every other state.
        var unsettled = Unsettled(runtime, report, maxEnginePasses);
        return Status(runtime, RootState.Pending, runtime.StateNotice is { } notice ? $"{notice}. {unsettled}" : unsettled);
    }

    /// <summary>
    /// Why a pass ended with the root unsettled when nothing else held it: a run that used every engine pass it was given
    /// is said to have, apart from one stopped early, with what the engine still had and the items under way, so a root
    /// that is working cannot be read as one that is stuck, nor the other way round.
    /// </summary>
    private static string Unsettled(RootRuntime runtime, PassReport report, int maxEnginePasses)
    {
        var ending = report.Passes >= maxEnginePasses
            ? maxEnginePasses == 1
                ? "Still syncing after the first check"
                : string.Create(CultureInfo.InvariantCulture, $"Still syncing after {maxEnginePasses} checks")
            : $"Still syncing after {Counted(report.Passes, "check", "checks")}";
        var left = runtime.Host.Outstanding();
        var underWay = runtime.Host.Activity.InProgress.Count;
        var parts = new List<string>(left);
        if (underWay > 0)
        {
            parts.Add($"{Counted(underWay, "item", "items")} in progress");
        }

        return parts.Count == 0 ? $"{ending}. Sync will continue" : $"{ending}, with {string.Join(", ", parts)}. Sync will continue";
    }

    private RootStatus Status(RootRuntime runtime, RootState state, string? reason) =>
        new(
            runtime.Root.Id,
            runtime.Root.Binding.Path,
            state,
            reason ?? runtime.StateNotice,
            [.. runtime.Local.Coverage.Gaps, .. runtime.Exclusions.Excluded.Select(path => new CoverageGap(path, CoverageGapKind.Excluded))],
            [.. runtime.Host.Activity.Failures, .. runtime.Guard?.Waiting ?? [], .. runtime.Attempts?.Unconfirmed ?? []],
            _journal.Operations.Generation(runtime.Root.Id),
            Exclusions: runtime.Exclusions.Rules.Patterns);

    /// <summary>
    /// Holds back every local file whose path also holds a remote file of the same size, or of a size the remote does
    /// not state, so the engine's first synchronisation of this state adopts files already on both sides instead of
    /// duplicating them. Proton states no size for a native document, whose placeholder is empty, so a placeholder that
    /// was not held would be kept beside a fresh download as a name-clash copy, and that copy uploaded to Proton as an
    /// ordinary empty file. Holding decides nothing: the download onto a held file keeps it only if their bytes are equal.
    /// </summary>
    /// <remarks>
    /// Both sides are counted together first, because after the first synchronisation the engine holds every file of
    /// either. A root whose two sides together hold more than the files left to it of the supported number is refused
    /// with nothing held and its adoption still pending, before the engine learns of any remote file; its next count
    /// lets the comparison be made again. Each side is listed no further than one past that room, so a vast remote folder
    /// is never held in memory to be counted. A local folder whose listing is refused is compared as
    /// <see cref="LocalFilesToCompareAsync"/> says.
    /// </remarks>
    private async Task AdoptAsync(RootRuntime runtime, CancellationToken cancellationToken)
    {
        var room = SupportedFiles is { } supported ? supported - FilesHeldBeside(runtime.Root.Id, earlierOnly: true, supported) : (long?)null;
        var remoteFiles = await FilesAsync(runtime.Remote.Client, RemoteRootInfo(runtime), cancellationToken, room).ConfigureAwait(false);
        var localFiles = await LocalFilesToCompareAsync(runtime.Local, NodeInfo<long>.Directory().WithId(runtime.Root.Binding.RootNodeId), remoteFiles, room, cancellationToken).ConfigureAwait(false);
        var together = localFiles.Count + remoteFiles.Keys.Count(path => !localFiles.ContainsKey(path));
        if (together > room)
        {
            runtime.BeyondSupportedSize = $"This folder and its Proton Drive folder together exceed the {room} files the app has room for. Nothing was synced. Reduce the file count; sync will compare the folders again";
            return;
        }

        runtime.CountedFiles = together;
        // An excluded file is never offered to the engine, so holding it would only wait for the hold's release.
        var held = localFiles
            .Where(file => remoteFiles.TryGetValue(file.Key, out var size) && (size == file.Value || size < 0) && !runtime.Exclusions.Excludes(file.Key, isDirectory: false))
            .Select(file => file.Key)
            .ToArray();
        _registry.SettleAdoption(runtime.Root.Id, held);
        foreach (var path in held)
        {
            runtime.Local.Adoption.Hold(path);
        }

        runtime.PendingAdoption = false;
    }

    /// <summary>
    /// Proves a root's state directory belongs to the root's current epoch and that its stores are sound, before
    /// anything opens them. State from another epoch, state that cannot prove its epoch, or a damaged engine store is
    /// moved whole into quarantine; a damaged baseline store is moved aside alone. Returns why the root must be adopted
    /// afresh, or null when its engine state can be used.
    /// </summary>
    /// <exception cref="StateDamagedException">A store could not be read, so its condition is unknown.</exception>
    private string? PrepareState(RegisteredRoot root, string directory)
    {
        string? reason = null;
        if (Directory.Exists(directory))
        {
            var epochFile = Path.Combine(directory, EpochFileName);
            var recorded = File.Exists(epochFile) ? File.ReadAllText(epochFile).Trim() : null;
            if (recorded != root.Epoch)
            {
                reason = recorded is null
                    ? "Couldn't confirm which synced folder the saved sync data belongs to"
                    : "The saved sync data belongs to an earlier setup of this folder";
            }
            else
            {
                foreach (var store in EngineStores)
                {
                    var condition = StateIntegrity.Check(Path.Combine(directory, store));
                    if (condition == StoreCondition.Unreadable)
                    {
                        throw new StateDamagedException(Path.Combine(directory, store), condition);
                    }

                    if (condition == StoreCondition.Damaged)
                    {
                        reason = $"The saved sync data in {store} is damaged";
                        break;
                    }
                }

                // Stores an older engine wrote are brought forward by the engine itself; any it does not fully know are not opened.
                if (reason is null && EngineStores.All(store => File.Exists(Path.Combine(directory, store))))
                {
                    _engineSchema ??= EngineSchema.Fresh(Path.Combine(_stateDirectory, "engine-schema-probe"));
                    if (EngineSchema.Compare(directory, _engineSchema) == EngineSchemaMatch.Other)
                    {
                        reason = "The saved sync data was written by a newer or different sync component";
                    }
                }
            }

            if (reason is not null)
            {
                Quarantine(root.Id, directory, [directory], reason);
            }
            else
            {
                var baselines = Path.Combine(directory, BaselineStore);
                var condition = StateIntegrity.Check(baselines);
                if (condition == StoreCondition.Unreadable)
                {
                    throw new StateDamagedException(baselines, condition);
                }

                if (condition == StoreCondition.Damaged)
                {
                    Quarantine(root.Id, directory, Directory.GetFiles(directory, BaselineStore + "*"), $"The saved file comparison data in {BaselineStore} is damaged; every file will be checked again, and some may be uploaded once more");
                }
            }
        }

        var fresh = !EngineStores.Any(store => File.Exists(Path.Combine(directory, store)));
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, EpochFileName + ".new");
        File.WriteAllText(temporary, root.Epoch);
        File.Move(temporary, Path.Combine(directory, EpochFileName), overwrite: true);
        return fresh ? reason ?? string.Empty : null;
    }

    /// <summary>Moves state that cannot be trusted under the quarantine directory, keeping every byte, and records where.</summary>
    private void Quarantine(int rootId, string directory, string[] paths, string reason)
    {
        var target = Path.Combine(_stateDirectory, "quarantine", $"root-{rootId.ToString(CultureInfo.InvariantCulture)}-{Time.GetUtcNow():yyyyMMdd'T'HHmmssfff}");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (paths.Length == 1 && paths[0] == directory)
        {
            Directory.Move(directory, target);
        }
        else
        {
            Directory.CreateDirectory(target);
            foreach (var path in paths)
            {
                File.Move(path, Path.Combine(target, Path.GetFileName(path)));
            }
        }

        _journal.Quarantines.Record(rootId, reason, target, Time.GetUtcNow());
    }

    /// <summary>
    /// Runs the engine over a root, then writes the content baselines the pass changed. The run ends early once an item
    /// fails for want of the network, the remote side's link state records a failure, or the remote refuses a change at
    /// the account's role: the engine would retry on every further pass, each retry meeting the same dead link or the
    /// same refusal, so the root is reported with the failure listed and the next driver pass tries again. A stop request,
    /// a pause, a held deletion waiting for the engine to pair the local files it reaches, and the session ending each end
    /// the run the same way, with its work still outstanding.
    /// </summary>
    /// <param name="runtime">The root to run.</param>
    /// <param name="maxEnginePasses">The most engine passes the run takes before it ends with work still outstanding.</param>
    /// <param name="storageRefusals">The root's storage refusals when it was last proved; any more ends the run.</param>
    /// <param name="cancellationToken">Ends the engine's run.</param>
    private async Task<PassReport> RunAsync(RootRuntime runtime, int maxEnginePasses, long storageRefusals, CancellationToken cancellationToken)
    {
        var networkFailures = runtime.Host.Activity.NetworkFailures;
        var refusals = runtime.Host.Activity.RemoteRefusals;
        var linkFailures = runtime.Remote.Link?.Failures ?? 0;
        try
        {
            var report = await runtime.Host.RunUntilQuiescentAsync(
                maxEnginePasses,
                cancellationToken,
                stopWhen: () => _stopRequested || runtime.Paused || runtime.Guard?.AwaitsPairing == true || runtime.Remote.Session?.Ended is not null
                    || runtime.Host.Activity.NetworkFailures > networkFailures
                    || runtime.Host.Activity.RemoteRefusals > refusals
                    || (runtime.Remote.Link?.Failures ?? 0) > linkFailures
                    || runtime.Local.StorageRefusals > storageRefusals).ConfigureAwait(false);

            // A whole read ends with the run that leaves the engine's remote adapter nothing to detect, before anything after
            // the run asks for another, so a request made later in the pass, as a create released or a commit found missing
            // makes where the source takes no hand-over, asks for a read of its own rather than joining one already finished;
            // a run that ends with updates still to detect leaves the read under way.
            if ((runtime.Remote.Events as IRemoteWholeRead)?.WholeReads is { UnderWay: not null } reads && !runtime.Host.RemoteHasUpdatesToDetect)
            {
                reads.Ended();
            }

            return report;
        }
        finally
        {
            runtime.Baselines.Flush();
        }
    }

    private static NodeInfo<string> RemoteRootInfo(RootRuntime runtime) => NodeInfo<string>.Directory().WithId(runtime.Remote.RootId);

    /// <summary>
    /// Every file below a root, by relative path, with its size, read through the replica's own client, or the first files
    /// listed, one past <paramref name="limit"/>, when there are more.
    /// </summary>
    private static async Task<Dictionary<string, long>> FilesAsync<TId>(IFileSystemClient<TId> client, NodeInfo<TId> root, CancellationToken cancellationToken, long? limit = null)
        where TId : IEquatable<TId> =>
        (await FileNodesAsync(client, root, cancellationToken, limit).ConfigureAwait(false)).ToDictionary(file => file.Key, file => file.Value.Size, StringComparer.Ordinal);

    /// <summary>
    /// Every local file below a root, by relative path, with its size, for the first comparison with the remote files
    /// <paramref name="remoteFiles"/>, or the first files listed, one past <paramref name="limit"/>, when there are more.
    /// </summary>
    /// <remarks>
    /// A folder below the root whose listing is refused, as one holding names that differ only in case is, is left out
    /// when the remote holds no file beneath its path, compared without regard to case as Proton compares names: there
    /// is nothing there to adopt, and the engine leaves a folder it cannot list as it is until its listing succeeds. Where
    /// the remote does hold a file beneath it, or the root itself cannot be listed, the refusal stands, so no file on both
    /// sides is ever left unheld.
    /// </remarks>
    private static async Task<Dictionary<string, long>> LocalFilesToCompareAsync(LinuxFileSystemClient local, NodeInfo<long> root, IReadOnlyDictionary<string, long> remoteFiles, long? limit, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, long>(StringComparer.Ordinal);
        var pending = new Stack<(NodeInfo<long> Directory, string Path)>([(root, string.Empty)]);
        while (pending.TryPop(out var directory))
        {
            var children = new List<NodeInfo<long>>();
            try
            {
                await foreach (var child in local.EnumerateAsync(directory.Directory, cancellationToken).ConfigureAwait(false))
                {
                    children.Add(child);
                }
            }
            catch (FileSystemClientException<long>) when (directory.Path.Length > 0
                && !remoteFiles.Keys.Any(path => path.StartsWith(directory.Path + "/", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            foreach (var child in children)
            {
                var path = directory.Path.Length == 0 ? child.Name : $"{directory.Path}/{child.Name}";
                if (child.Attributes.HasFlag(FileAttributes.Directory))
                {
                    pending.Push((child, path));
                }
                else
                {
                    files[path] = child.Size;
                    if (files.Count > limit)
                    {
                        return files;
                    }
                }
            }
        }

        return files;
    }

    /// <summary>
    /// Every file below a root, by relative path, as the replica's own client lists it, or the first files listed, one
    /// past <paramref name="limit"/>, when there are more.
    /// </summary>
    private static async Task<Dictionary<string, NodeInfo<TId>>> FileNodesAsync<TId>(IFileSystemClient<TId> client, NodeInfo<TId> root, CancellationToken cancellationToken, long? limit = null)
        where TId : IEquatable<TId>
    {
        // Paths are built from the names walked, because a client need not report a listed node's path: Proton's
        // listing gives children by identity and name only, and every remote file would otherwise share one empty path.
        var files = new Dictionary<string, NodeInfo<TId>>(StringComparer.Ordinal);
        var pending = new Stack<(NodeInfo<TId> Directory, string Path)>([(root, string.Empty)]);
        while (pending.TryPop(out var directory))
        {
            await foreach (var child in client.EnumerateAsync(directory.Directory, cancellationToken).ConfigureAwait(false))
            {
                var path = directory.Path.Length == 0 ? child.Name : $"{directory.Path}/{child.Name}";
                if (child.Attributes.HasFlag(FileAttributes.Directory))
                {
                    pending.Push((child, path));
                }
                else
                {
                    files[path] = child;
                    if (files.Count > limit)
                    {
                        return files;
                    }
                }
            }
        }

        return files;
    }

    private RootRuntime CreateRuntime(RegisteredRoot root)
    {
        var remote = _remoteFor(root);
        var stateDirectory = Path.Combine(_stateDirectory, "roots", root.Id.ToString(CultureInfo.InvariantCulture));
        var adoption = PrepareState(root, stateDirectory);
        if (adoption is not null)
        {
            // Recorded before any store is opened, so a stop before the adoption is made leaves it pending.
            _registry.MarkAdoptionPending(root.Id);
        }

        var baselines = new SqliteContentBaselines(Path.Combine(stateDirectory, "ContentBaselines.sqlite"));
        InotifyEventLog? createdEvents = null;
        try
        {
            return Assemble(root, remote, stateDirectory, adoption, baselines, out createdEvents);
        }
        catch
        {
            createdEvents?.Dispose();
            baselines.Dispose();
            throw;
        }
    }

    private RootRuntime Assemble(RegisteredRoot root, RemoteReplica remote, string stateDirectory, string? adoption, SqliteContentBaselines baselines, out InotifyEventLog? createdEvents)
    {
        var local = new LinuxFileSystemClient(
            root.Binding,
            new RootInfo<long>(root.Id, LocalCommitReceipts.LocalVolumeId, root.Binding.RootNodeId) { IsEnabled = true, LocalPath = root.Binding.Path },
            new CoverageReport(),
            new RecoveryArea(Time) { BudgetBytes = _recoveryBudget })
        {
            ContentBaselines = baselines,
            ListingGate = ListingGate,
        };
        var receipts = new LocalCommitReceipts(_journal, root.Id, Time);
        local.CommitLog = receipts;
        local.ReservedTopLevelNames = EngineHost.ReservedTopLevelNames;
        var engineStore = new EngineKnownNames(Path.Combine(stateDirectory, "LocalAdapter.sqlite"), LocalCommitReceipts.LocalVolumeId);
        var localEvents = createdEvents = new InotifyEventLog(local, LocalCommitReceipts.LocalVolumeId, UserWatchLimit?.Invoke())
        {
            EngineHoldsName = engineStore.Holds,
            EngineHoldsObject = engineStore.HoldsObject,
        };
        RootRuntime? runtime = null;
        // Every remote request the root's pass makes, through the engine's client or the inspector, is counted next to
        // the remote adapter, so the work ledger sees it and the time it waits.
        remote = remote with { Inspector = remote.Inspector is { } inspected ? new CountingInspector(inspected) : null };
        var counted = new CountingRemoteClient(remote.Client);
        var attempts = remote.Inspector is { } inspector ? new AttemptGuard(counted, inspector, _journal, root.Id, Time) : null;
        IFileSystemClient<string> remoteClient = attempts is null ? counted : attempts;
        // Rules that cannot be read stop the root's start: running it without them would offer the engine everything
        // they keep out.
        var exclusions = new ExclusionScope { Rules = ExclusionRules.Parse(_registry.ExclusionPatterns(root.Id)) };
        // The local client reads the scope's rules as they stand, so an excluded entry it cannot open never stops a
        // listing, the first comparison's included, under the rules of the moment.
        local.Excluded = exclusions.Excludes;

        // Excluded entries leave the remote feed before the deletion guard reads it, so the guard never holds or
        // preserves a deletion the engine will not see.
        IEventLogClient<string> remoteEvents = new ExcludingEventLog<string>(remote.Events, exclusions, exclusions.Remote);
        DeletionGuard? deletionGuard = null;
        SuppressionFilter? suppressionFilter = null;
        if (remote.Inspector is { } reader)
        {
            var guard = deletionGuard = new DeletionGuard(remoteEvents, reader, local, localEvents.RequestRescan, _journal, root.Id, root.Epoch, Time);
            guard.Preserved += () => DeletionGuardPreserved?.Invoke();
            remoteEvents = suppressionFilter = new SuppressionFilter(guard, reader, _journal, root.Id, root.Epoch, Time);
        }

        var gated = new DestructiveCommitGate(
            remoteClient,
            () => runtime is { Paused: false, Trusted: true } && runtime.Local.CheckRoot() == RootCheck.Verified,
            remoteId => _journal.Suppressions.Record(root.Id, root.Epoch, remoteId, Time.GetUtcNow()),
            () => deletionGuard?.HeldBatches > 0 || runtime is { Paused: true },
            () => local.CheckRoot() == RootCheck.Verified,
            remote.Inspector is { } liveness
                ? async remoteId => (await liveness.GetNodeAsync(remoteId, CancellationToken.None).ConfigureAwait(false)).Kind == RemoteLookupKind.Live
                : null,
            remoteId => _journal.Suppressions.End(root.Id, root.Epoch, remoteId, "its removal failed and the object reads live", Time.GetUtcNow()));
        var budgeted = new BudgetedTransfers(gated, _transfers, root.Id);
        var host = new EngineHost(
            stateDirectory,
            new ExcludingFileSystemClient<long>(
                new LocalChangeGate(new EngineConflictRecorder(LocalClientDecorator?.Invoke(local) ?? local, _journal, root.Id, Time), () => runtime is { Paused: true }),
                exclusions,
                exclusions.Local),
            new CountingEvents<long>(new ExcludingEventLog<long>(localEvents, exclusions, exclusions.Local)),
            new ExcludingFileSystemClient<string>(RemoteClientDecorator?.Invoke(budgeted) ?? budgeted, exclusions, exclusions.Remote),
            new CountingEvents<string>(remoteEvents),
            _loggerFactory,
            new EngineDiagnostics(),
            () => local.Listings);
        if (remote.Events is IEngineCursorSource cursorSource)
        {
            cursorSource.UseCursorStore(host.RemoteProperties, host.RemotePropertiesOnScheduler);
        }

        // The verifier lists through the engine's own client beneath the same exclusion and uncertain-create filters, with
        // a record of excluded objects of its own, because the exclusion layer rewrites its record at every listing and
        // status reads the engine's. A place that cannot be opened leaves the root running without a verifier.
        RemoteVerifier? verifier = null;
        string? verifierProblem = null;
        try
        {
            verifier = new RemoteVerifier(
                VerifierPlace.Open(stateDirectory, root.Epoch, remote.RootId, Time),
                new ExcludingFileSystemClient<string>(remoteClient, exclusions, new ExcludedObjects()),
                folder => host.RemoteChildrenAsync(folder, remote.VolumeId),
                remote.RootId,
                () => remote.Session?.Ended is not null,
                remote.Inspector is { } states ? states.StatesAsync : null,
                identities => host.RemoteNodesAsync(identities, remote.VolumeId));
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            verifierProblem = $"Couldn't open the saved background-check progress: {exception.Message}";
        }

        runtime = new RootRuntime(root, local, localEvents, baselines, receipts, host, remote, attempts)
        {
            Guard = deletionGuard,
            Filter = suppressionFilter,
            Exclusions = exclusions,
            Pause = root.Paused ? new RootPause(_registry.PausedUntil(root.Id)) : null,
            PendingAdoption = _registry.AdoptionPending(root.Id),
            StateNotice = string.IsNullOrEmpty(adoption) ? null : $"{adoption}; the saved data was set aside for recovery and a fresh comparison of this folder was started",
            Verifier = verifier,
            VerifierProblem = verifierProblem,
        };
        local.Adoption.Released += (_, _) => localEvents.RequestRescan();
        if (verifier is not null && remote.Events is IRemoteWholeRead joined)
        {
            // A request that joins a whole read leaves a walk due, written into the place as the request is made, so it
            // outlasts a stop before the read ends; a place that cannot take it leaves the walk due in memory alone.
            joined.WholeReads.WalkBecameDue = () =>
            {
                try
                {
                    verifier.Place.MarkWalkDue();
                }
                catch (Microsoft.Data.Sqlite.SqliteException exception)
                {
                    LifecycleLog?.Invoke($"root {root.Id} {root.Binding.Path}: the walk a joined whole read leaves due could not be kept: {exception.Message}");
                }
            };
        }

        return runtime;
    }

    /// <summary>A running root's background verifier, or null when the root is not running or has none.</summary>
    internal RemoteVerifier? VerifierFor(int rootId) => _roots.TryGetValue(rootId, out var runtime) ? runtime.Verifier : null;

    /// <summary>
    /// Reads again a running root's candidates found before its last pass to end began, and hands those still standing to
    /// its event source, which delivers them at its next reading behind every layer a feed change passes; null when the
    /// root is not running, has no verifier, has not yet ended a pass, or its source takes no hand-over.
    /// </summary>
    /// <remarks>
    /// A candidate is read again only once a whole pass has run since it was found, the first that could deliver it: one a
    /// pass records as it ends, as a released create is, waits for the pass after. The source takes the differences
    /// before the place records them handed over, so a stop between the two leaves them ready, and the next call hands
    /// them over again; and a difference handed over stays in the place until a reading after a later pass finds both
    /// sides agreeing, so one whose delivery a stop lost is handed over again. The call holds the root's step gate, as the
    /// walk loop's own hand-over does, so it never runs beside a pass or a step.
    /// </remarks>
    internal async Task<VerifierReadAgain?> HandOverAsync(int rootId, CancellationToken cancellationToken)
    {
        if (!_roots.TryGetValue(rootId, out var runtime))
        {
            return null;
        }

        await runtime.StepGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return runtime.LastPassBegan is { } passBegan ? await HandOverHeldAsync(runtime, passBegan, cancellationToken).ConfigureAwait(false) : null;
        }
        finally
        {
            runtime.StepGate.Release();
        }
    }

    /// <summary>
    /// Gives a root's event source differences the client's own guards proved outside any walk, to be delivered behind
    /// every layer a feed change passes; false when the source takes no hand-over, so the caller reads the root whole.
    /// </summary>
    private static bool HandedOver(RootRuntime runtime, IEnumerable<VerifierCandidate> differences)
    {
        if (runtime.Remote.Events is not IRemoteHandOver source)
        {
            return false;
        }

        var given = differences.ToList();
        if (given.Count > 0)
        {
            source.HandOver(given);
        }

        return true;
    }

    /// <summary>
    /// Hands over a root's differences as <see cref="HandOverAsync"/> does, with the root's step gate already held, reading
    /// again those found before <paramref name="passBegan"/>, the start of the root's last pass to end.
    /// </summary>
    private static async Task<VerifierReadAgain?> HandOverHeldAsync(RootRuntime runtime, DateTimeOffset passBegan, CancellationToken cancellationToken)
    {
        if (runtime.Verifier is not { } verifier || runtime.Remote.Events is not IRemoteHandOver source)
        {
            return null;
        }

        var outcome = await verifier.ReadAgainAsync(passBegan, cancellationToken).ConfigureAwait(false);
        var ready = verifier.Place.Ready();
        if (ready.Count > 0)
        {
            source.HandOver(ready);
            verifier.Place.Handed(ready.Select(candidate => candidate.Id));
        }

        return outcome;
    }

    /// <summary>Walks the remote folder of every running root with a verifier in the background until the stop, at the service's timing.</summary>
    public Task RunWalksAsync(PressurePacer pacer, CancellationToken stop) => RunWalksAsync(pacer, WalkTiming.Default, stop);

    /// <summary>
    /// Walks the remote folder of every running root with a verifier in the background until the stop, one turn at a time
    /// across all roots taken in turn, each behind the pacer, so the account's roots share one budget. A root is passed
    /// over while it is paused, while its walk or every walk waits out a back-off, while its finished walk is not yet due
    /// again, and while its own pass holds its step gate, so a walk yields to the root's work rather than queueing behind
    /// it. The loop runs on the thread pool from its first turn, so a run of turns that each complete without waiting
    /// never holds the thread that started it.
    /// </summary>
    internal Task RunWalksAsync(PressurePacer pacer, WalkTiming timing, CancellationToken stop) =>
        Task.Run(() => WalkLoopAsync(pacer, timing, stop), CancellationToken.None);

    private async Task WalkLoopAsync(PressurePacer pacer, WalkTiming timing, CancellationToken stop)
    {
        var waits = new WalkWaits(timing, Time);
        var handedFor = new Dictionary<int, DateTimeOffset>();
        var turn = 0;
        while (!stop.IsCancellationRequested)
        {
            var roots = _roots.Values
                .Where(runtime => runtime is { Paused: false, Verifier: not null, WalkStop.IsCancellationRequested: false } && !waits.Holds(runtime.Root.Id))
                .OrderBy(runtime => runtime.Root.Id)
                .ToList();
            var moved = false;
            var held = false;
            var limited = false;
            try
            {
                for (var tried = 0; tried < roots.Count && !moved && !limited; tried++)
                {
                    var index = turn % roots.Count;
                    turn = index + 1;
                    var rootId = roots[index].Root.Id;
                    switch (await WalkStepAsync(roots[index], pacer, timing, handedFor, stop).ConfigureAwait(false))
                    {
                        case WalkTurn.Stepped:
                            moved = true;
                            waits.Moved(rootId);
                            break;
                        case WalkTurn.HandedOver:
                            moved = true;
                            break;
                        case WalkTurn.Held:
                            held = true;
                            break;
                        case WalkTurn.Waited:
                            waits.Waited(rootId);
                            break;
                        case WalkTurn.RateLimited:
                            waits.RateLimited();
                            limited = true;
                            break;
                    }
                }

                if (!moved)
                {
                    await Task.Delay(held ? timing.Busy : timing.Idle, Time, stop).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// What the lifecycle log says of a turn of a root's walk that faulted, after the root, so a reader of the log recognises
    /// such a fault by this text alone.
    /// </summary>
    internal const string WalkTurnFailed = "a turn of its walk failed";

    /// <summary>
    /// Takes one turn of a root's walk behind the pacer and under the root's step gate, and says how it went: the root's
    /// differences handed over when a pass of it has ended since its last hand-over, otherwise a fresh walk begun when a
    /// whole read that a request joined has ended, or its finished walk begun again once it is due, and a step of the walk
    /// taken. The place is read only under the gate, which the root's stop takes before closing the place and then keeps,
    /// so a stopped root's turn finds the gate held, never a closed place.
    /// A fault is logged and holds the root's walk through a back-off, never another root's. A hand-over that faults is
    /// tried again at the root's first turn after its back-off.
    /// </summary>
    private async Task<WalkTurn> WalkStepAsync(RootRuntime runtime, PressurePacer pacer, WalkTiming timing, Dictionary<int, DateTimeOffset> handedFor, CancellationToken stop)
    {
        await pacer.WaitAsync(stop).ConfigureAwait(false);
        if (!await runtime.StepGate.WaitAsync(0, stop).ConfigureAwait(false))
        {
            return WalkTurn.Held;
        }

        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, runtime.WalkStop.Token);
            var rootId = runtime.Root.Id;
            if (runtime.LastPassBegan is { } passBegan && _latest.GetValueOrDefault(rootId)?.PassEndedAt is { } passEnded && (!handedFor.TryGetValue(rootId, out var handed) || passEnded > handed))
            {
                await HandOverHeldAsync(runtime, passBegan, either.Token).ConfigureAwait(false);
                handedFor[rootId] = passEnded;
                return WalkTurn.HandedOver;
            }

            var verifier = runtime.Verifier!;
            var reads = (runtime.Remote.Events as IRemoteWholeRead)?.WholeReads;
            if (reads?.UnderWay is null && (reads?.TakeWalkDue() == true || verifier.Place.WalkDue))
            {
                // A request that joined a whole read may have come after the read listed folders the request concerns,
                // so every folder is walked afresh once the read ends, whatever the cadence. The place keeps the walk due
                // across a stop, so a restart before the read ends begins it once no read is under way.
                verifier.BeginAgain();
            }
            else if (verifier.Place.FinishedAt is { } finished)
            {
                if (Time.GetUtcNow() < timing.NextWalk(verifier.Place.BeganAt, finished))
                {
                    return WalkTurn.Finished;
                }

                verifier.BeginAgain();
            }

            switch (await verifier.StepAsync(either.Token).ConfigureAwait(false))
            {
                case { Step: VerifierStep.Wait, Reason: VerifierGapReason.RateLimited }:
                    return WalkTurn.RateLimited;
                case { Step: VerifierStep.Wait }:
                    return WalkTurn.Waited;
                case { Step: VerifierStep.Finished }:
                    // A finished walk is the daily occasion on which the suppression of an object emptied from Trash is
                    // retired, since no update about the object ever ends it.
                    runtime.SuppressionSweepDue = true;
                    return WalkTurn.Stepped;
                case { Step: VerifierStep.Gap, Reason: VerifierGapReason.Other, Folder: var folder, Error: { } error }:
                    // The place counts such a gap by its reason alone, so this line is the only record of what stopped it.
                    LifecycleLog?.Invoke($"root {runtime.Root.Id} {runtime.Root.Binding.Path}: the walk's listing of folder {folder} stopped for the reason other: {error}");
                    return WalkTurn.Stepped;
                default:
                    return WalkTurn.Stepped;
            }
        }
        catch (OperationCanceledException) when (runtime.WalkStop.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            return WalkTurn.Held;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !(exception is OperationCanceledException && stop.IsCancellationRequested))
        {
            // A cancellation neither token asked for, as a request timing out can raise, is a fault like any other.
            LifecycleLog?.Invoke($"root {runtime.Root.Id} {runtime.Root.Binding.Path}: {WalkTurnFailed}: {exception.Message}");
            return WalkTurn.Waited;
        }
        finally
        {
            runtime.StepGate.Release();
        }
    }

    /// <summary>How one root's turn in the walk loop went.</summary>
    private enum WalkTurn
    {
        /// <summary>The walk moved: a folder was listed or counted as a gap, or the walk finished; the root's back-off and the account's end.</summary>
        Stepped,

        /// <summary>The root's differences were handed over, which moves no walk, so no back-off ends.</summary>
        HandedOver,

        /// <summary>The root's pass or stop held its gate; the root is tried again after the busy wait when no other root moved.</summary>
        Held,

        /// <summary>The step waited on a condition of the link, the servers, the session or the root's own folder, or the turn faulted; the root's walk backs off.</summary>
        Waited,

        /// <summary>Proton limited the account's rate; every root's walk backs off.</summary>
        RateLimited,

        /// <summary>The root's walk is finished and not yet due again.</summary>
        Finished,
    }

    /// <summary>A running root's step gate, which its pass, its walk's steps and its stop take; null when the root is not running.</summary>
    internal SemaphoreSlim? StepGateFor(int rootId) => _roots.TryGetValue(rootId, out var runtime) ? runtime.StepGate : null;

    /// <summary>Each running root's engine activity, read without waiting for a pass.</summary>
    public IReadOnlyList<RootActivity> Activity() =>
        [.. _roots.Values.OrderBy(runtime => runtime.Root.Id).Select(runtime => new RootActivity(runtime.Root.Id, runtime.Host.Activity.InProgress, runtime.Host.Activity.Recent))];

    /// <summary>
    /// Whether a pause's end names its offset from UTC. A time without one would be read in the service's own zone, which a
    /// caller reaching the socket from another machine need not share, so the pause would end at another instant than the
    /// one meant.
    /// </summary>
    private static bool StatesItsOffset(string time) =>
        DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var stated) && stated.Kind != DateTimeKind.Unspecified;

    private void SetPaused(int rootId, bool paused, DateTimeOffset? until = null)
    {
        _registry.SetPaused(rootId, paused, until);
        _roots[rootId].Pause = paused ? new RootPause(until) : null;
    }

    /// <summary>A root's pause: until a time, or until it is resumed when <paramref name="Until"/> is null.</summary>
    private sealed record RootPause(DateTimeOffset? Until);

    private sealed class RootRuntime(
        RegisteredRoot root,
        LinuxFileSystemClient local,
        InotifyEventLog localEvents,
        SqliteContentBaselines baselines,
        LocalCommitReceipts receipts,
        EngineHost host,
        RemoteReplica remote,
        AttemptGuard? attempts)
    {
        /// <summary>The property in the engine's remote store holding when a pass of the root last ended up to date.</summary>
        private const string LastSettledKey = "DriveLinux.LastSettledAt";

        /// <summary>
        /// Held by a pass of the root and by a step of its walk, so the two never run together, and taken for good by the
        /// root's stop before it closes the walk's place.
        /// </summary>
        public SemaphoreSlim StepGate { get; } = new(1, 1);

        /// <summary>Cancelled when the root stops, ending a step of its walk in flight.</summary>
        public CancellationTokenSource WalkStop { get; } = new();

        /// <summary>
        /// Gets or sets when the root's last pass to end began, or null before the first since the root started; written by
        /// the pass and read by the hand-over, each under the step gate.
        /// </summary>
        public DateTimeOffset? LastPassBegan { get; set; }

        private long _countedFiles = -1;
        private long _readListingsBase;
        private long _foldersKnown = -1;
        private DateTimeOffset? _lastSettled;
        private bool _lastSettledRead;
        private RootPause? _pause;
        private bool _trusted;
        private bool _suppressionSweepDue = true;

        /// <summary>
        /// Gets or sets the remote listings the root had made when the pass that may deliver a whole read began. Status
        /// reads it from any thread, so it is read and written whole.
        /// </summary>
        public long ReadListingsBase
        {
            get => Volatile.Read(ref _readListingsBase);
            set => Volatile.Write(ref _readListingsBase, value);
        }

        /// <summary>
        /// Gets or sets the folders the engine's remote store held at the last count, or null before the first. Status reads
        /// it from any thread, so it is read and written whole.
        /// </summary>
        public long? FoldersKnown
        {
            get => Volatile.Read(ref _foldersKnown) is var known and >= 0 ? known : null;
            set => Volatile.Write(ref _foldersKnown, value ?? -1);
        }

        public AttemptGuard? Attempts { get; } = attempts;

        public RemoteReplica Remote { get; } = remote;

        public RegisteredRoot Root { get; } = root;

        public LinuxFileSystemClient Local { get; } = local;

        public InotifyEventLog LocalEvents { get; } = localEvents;

        public SqliteContentBaselines Baselines { get; } = baselines;

        public LocalCommitReceipts Receipts { get; } = receipts;

        public EngineHost Host { get; } = host;

        /// <summary>
        /// Gets or sets the root's pause, or null while it is not paused. A pause and its end are one object, read and
        /// written whole with a barrier, because the engine's destructive commit gate and the pass each take it on their
        /// own threads, and each must see one pause with its own end.
        /// </summary>
        public RootPause? Pause
        {
            get => Volatile.Read(ref _pause);
            set => Volatile.Write(ref _pause, value);
        }

        public bool Paused => Pause is not null;

        public DeletionGuard? Guard { get; init; }

        public SuppressionFilter? Filter { get; init; }

        /// <summary>Gets the root's background verifier, or null when its place could not be opened.</summary>
        public RemoteVerifier? Verifier { get; init; }

        /// <summary>Gets why the root has no verifier, or null when it has one.</summary>
        public string? VerifierProblem { get; init; }

        /// <summary>
        /// Gets when a pass of the root last ended with it up to date, read from the engine's remote store the first time
        /// it is asked for, so it survives a restart; null when no pass has since that store was created.
        /// </summary>
        public DateTimeOffset? LastSettledAt
        {
            get
            {
                if (!_lastSettledRead)
                {
                    _lastSettledRead = true;
                    _lastSettled = DateTimeOffset.TryParse(Host.RemoteProperties.Get<string>(LastSettledKey), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
                }

                return _lastSettled;
            }
        }

        /// <summary>Records that a pass of the root ended with it up to date at <paramref name="at"/>; called once the pass's engine runs have ended.</summary>
        public void Settled(DateTimeOffset at)
        {
            Host.RemoteProperties.Set(LastSettledKey, at.ToString("O", CultureInfo.InvariantCulture));
            _lastSettled = at;
            _lastSettledRead = true;
        }

        /// <summary>Gets the root's exclusion rules as both sides' filters read them.</summary>
        public ExclusionScope Exclusions { get; init; } = new();

        /// <summary>Gets or sets whether the root's files must be compared with the remote folder before its first pass.</summary>
        public bool PendingAdoption { get; set; }

        /// <summary>Gets or sets whether the root's files are to be counted at its next pass, as at its start.</summary>
        public bool SizeCheckDue { get; set; } = true;

        /// <summary>
        /// Gets or sets whether what a stop left of the root's local writes is still to be settled, because the root could not
        /// be proved its storage when it started; the first pass that proves it settles them before anything else reads it.
        /// </summary>
        public bool LocalRecoveryDue { get; set; }

        /// <summary>Whether the folders the engine holds are counted at the next pass, as at each local verification, so status never reads a count days old.</summary>
        public bool FoldersCountDue { get; set; }

        /// <summary>
        /// Gets or sets whether the root's suppressions are swept for objects gone for good at its next settled pass. The walk
        /// loop sets it on its own thread as a walk finishes, and the pass reads it on its, so it is read and written with a
        /// barrier.
        /// </summary>
        public bool SuppressionSweepDue
        {
            get => Volatile.Read(ref _suppressionSweepDue);
            set => Volatile.Write(ref _suppressionSweepDue, value);
        }

        /// <summary>
        /// Gets or sets the files the root held at its last count, stopped one past the supported number, or -1 before its
        /// first. Other roots' counts read it from their own passes, so it is read and written whole.
        /// </summary>
        public long CountedFiles
        {
            get => Volatile.Read(ref _countedFiles);
            set => Volatile.Write(ref _countedFiles, value);
        }

        /// <summary>Gets or sets why the root is refused as beyond its supported size, or null while it is within it.</summary>
        public string? BeyondSupportedSize { get; set; }

        /// <summary>Gets or sets why the root's state was rebuilt, shown with its status until its first synchronisation settles.</summary>
        public string? StateNotice { get; set; }

        /// <summary>
        /// Gets or sets whether the root's last check found its registered storage. The engine's destructive commit gate
        /// reads it on the engine's own threads, so it is read and written with a barrier.
        /// </summary>
        public bool Trusted
        {
            get => Volatile.Read(ref _trusted);
            set => Volatile.Write(ref _trusted, value);
        }

        /// <summary>Gets the work every pass of the root has done since the root started.</summary>
        public WorkCounters Work { get; } = new();

        /// <summary>Gets or sets the work the root's last completed pass did, or null before its first.</summary>
        public IReadOnlyDictionary<WorkKind, long>? LastPassWork { get; set; }
    }
}
