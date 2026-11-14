using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>
/// Adding and removing roots while the service runs, each as a plan and a commit against the plan's digest. Planning
/// reads the facts a commit depends on and changes nothing; a commit reads them again and fails, changing nothing, when
/// any has moved since the plan.
/// </summary>
/// <remarks>
/// <para>
/// Adding a root runs every registration rule at the plan, so a refused root is known before anything is committed, and
/// again at the commit, which registers it and starts it as a registration always does.
/// </para>
/// <para>
/// Removing a root stops synchronising it and nothing else. Its local folder, with its recovery area, and its remote
/// folder are left exactly as they are; its engine state is moved whole into an archive under the state directory, its
/// open operations are cancelled, and its identifier is retired for good. The plan lists what the root still holds, its
/// recovery entries, open conflicts and failing items, so the caller removes it knowing what stays behind in the folder.
/// </para>
/// <para>
/// The durable transitions behind both, and their completion at every start, belong to <see cref="RootLifecycle"/>;
/// here they are admitted, ordered against passes, and joined to starting and stopping each root's runtime.
/// </para>
/// </remarks>
public sealed partial class SyncDriver
{
    /// <summary>The journal's scope for operations that belong to the service rather than to one root, as adding a root does.</summary>
    public const int ServiceScope = 0;

    /// <summary>The roots removed from synchronisation, for inspection.</summary>
    public IReadOnlyList<RetiredRoot> RetiredRoots() => _registry.Retired();

    /// <summary>
    /// The plan for adding a root at a local path against a remote folder: the facts a commit will check again, and their
    /// digest. Every registration rule is applied, and planning changes nothing.
    /// </summary>
    /// <param name="path">The local folder the root would synchronise, probed now so the plan records the storage it was made from.</param>
    /// <param name="remoteRootId">The node identifier of the Proton folder the root would synchronise with.</param>
    /// <param name="cancellationToken">Ends the reads of Proton that prove the remote folder apart from the registered roots' folders, and the count of the local folder.</param>
    /// <param name="exclusions">
    /// Exclusion rules the root is registered with, so its first pass already leaves out what they name; they are part
    /// of the plan, so a commit with other rules is a stale plan.
    /// </param>
    /// <exception cref="RootRegistrationException">The root would be refused at registration, or a rule is refused, with the reason.</exception>
    public Task<(JsonObject Plan, string Digest)> PlanAddRootAsync(string path, string remoteRootId, CancellationToken cancellationToken, IReadOnlyList<string>? exclusions = null) =>
        PlanAddRootAsync(Bind(path), remoteRootId, CheckedExclusions(exclusions), cancellationToken);

    /// <summary>The plan for adding a root over storage already probed, so a commit registers exactly the facts it checked.</summary>
    private async Task<(JsonObject Plan, string Digest)> PlanAddRootAsync(LocalRootBinding binding, string remoteRootId, IReadOnlyList<string> exclusions, CancellationToken cancellationToken)
    {
        _lifecycle.RefuseTheStateDirectory(binding.Path);
        _registry.RefuseConflicts(binding, remoteRootId);
        await RefuseNestedRemoteFoldersAsync(remoteRootId, cancellationToken).ConfigureAwait(false);
        RefuseBeyondItsLimits(binding.Path, rootId: null, cancellationToken);
        return AdditionPlan(binding, "remote_root_id", (JsonNode)remoteRootId, exclusions);
    }

    /// <summary>
    /// The plan for adding a root at a local path against a remote folder that does not exist yet: <paramref name="names"/>,
    /// each inside the one before, to be created beneath the live folder <paramref name="under"/> when the plan is
    /// committed. Every rule that can be read before the folder exists is applied, and planning changes nothing on
    /// either side.
    /// </summary>
    /// <param name="path">The local folder the root would synchronise, probed now so the plan records the storage it was made from.</param>
    /// <param name="under">The node identifier of the live Proton folder the new folders are to be created beneath.</param>
    /// <param name="names">The names of the folders to create, each inside the one before; at least one.</param>
    /// <param name="cancellationToken">Ends the reads of Proton that prove <paramref name="under"/> lies inside no registered root's folder, and the count of the local folder.</param>
    /// <param name="exclusions">Exclusion rules the root is registered with, as for <see cref="PlanAddRootAsync(string, string, CancellationToken, IReadOnlyList{string})"/>.</param>
    /// <exception cref="RootRegistrationException">The root would be refused at registration, or a rule is refused, with the reason.</exception>
    public Task<(JsonObject Plan, string Digest)> PlanAddRootInNewFolderAsync(string path, string under, IReadOnlyList<string> names, CancellationToken cancellationToken, IReadOnlyList<string>? exclusions = null) =>
        PlanAddRootInNewFolderAsync(Bind(path), under, names, CheckedExclusions(exclusions), cancellationToken);

    private async Task<(JsonObject Plan, string Digest)> PlanAddRootInNewFolderAsync(LocalRootBinding binding, string under, IReadOnlyList<string> names, IReadOnlyList<string> exclusions, CancellationToken cancellationToken)
    {
        if (names.Count == 0)
        {
            throw new ArgumentException("A folder to create needs at least one name", nameof(names));
        }

        _lifecycle.RefuseTheStateDirectory(binding.Path);
        // A folder not created yet is no registered root's folder, so of the registry's conflicts only the local overlap
        // can be read; the scope no root takes stands for "except none".
        _registry.RefuseOverlap(binding, exceptRootId: ServiceScope);
        await RefuseInsideRemoteFoldersAsync(under, cancellationToken).ConfigureAwait(false);
        RefuseBeyondItsLimits(binding.Path, rootId: null, cancellationToken);
        return AdditionPlan(binding, "remote_create", new JsonObject
        {
            ["under"] = under,
            ["names"] = new JsonArray([.. names.Select(name => (JsonNode?)JsonValue.Create(name))]),
        }, exclusions);
    }

    /// <summary>
    /// An addition's plan and its digest: the service's generation, the storage the plan was made from, the remote folder
    /// under <paramref name="remoteKey"/>, and the rules, which a plan without any leaves out. A commit makes the plan again
    /// through the same route and compares the digests, so the fields keep this order.
    /// </summary>
    private (JsonObject Plan, string Digest) AdditionPlan(LocalRootBinding binding, string remoteKey, JsonNode remote, IReadOnlyList<string> exclusions)
    {
        var plan = new JsonObject
        {
            ["generation"] = _journal.Operations.Generation(ServiceScope),
            ["path"] = binding.Path,
            ["file_system_id"] = binding.FileSystemId.ToString(CultureInfo.InvariantCulture),
            ["root_node_id"] = binding.RootNodeId,
            [remoteKey] = remote,
        };
        if (exclusions.Count > 0)
        {
            plan["exclusions"] = new JsonArray([.. exclusions.Select(rule => (JsonNode?)JsonValue.Create(rule))]);
        }

        return (plan, Digest(plan));
    }

    /// <summary>Rules an addition carries, checked as a change of rules checks them; none when none are given.</summary>
    /// <exception cref="RootRegistrationException">A rule is refused, with the reason.</exception>
    private static IReadOnlyList<string> CheckedExclusions(IReadOnlyList<string>? exclusions)
    {
        try
        {
            return ExclusionRules.Parse(exclusions ?? []).Patterns;
        }
        catch (ExclusionRuleException exception)
        {
            throw new RootRegistrationException($"Can't use an exclusion rule: {exception.Message}");
        }
    }

    /// <summary>
    /// Refuses a folder that would take the roots past the files the service's memory can hold, or with more directories
    /// than can be watched, counted once by name without following a link. Proton's sync engine keeps every file of a
    /// root in memory several times over, and every root's engine runs in the one service under one memory limit, so roots
    /// beyond that number together would run the service into its limit rather than synchronise; a root that
    /// cannot be watched whole would be refused at every pass instead.
    /// </summary>
    /// <param name="path">The folder to count.</param>
    /// <param name="rootId">The root being bound to the folder, which is not counted beside it, or null for an addition.</param>
    /// <param name="cancellationToken">Ends the count of the folder, which on a whole machine takes as long as its tree does.</param>
    private void RefuseBeyondItsLimits(string path, int? rootId, CancellationToken cancellationToken = default)
    {
        var watches = (UserWatchLimit ?? InotifyEventLog.UserWatchLimit)();
        if (SupportedFiles is null && watches is null)
        {
            return;
        }

        // The user's limit is shared with every root the service already watches, so what they hold is not there for this folder.
        var watching = _roots.Where(root => root.Key != rootId).Sum(root => root.Value.LocalEvents.WatchCount);
        var beside = SupportedFiles is { } supported ? FilesHeldBeside(rootId, earlierOnly: false, supported) : 0;
        var (files, directories) = TreeCount.Of(path, SupportedFiles - beside, watches - watching, cancellationToken);
        if (files > SupportedFiles - beside)
        {
            throw new RootRegistrationException(beside == 0
                ? $"This folder has more than {SupportedFiles} files, beyond the app's memory limit. Reduce the file count before adding it"
                : $"This folder, plus {Counted(beside, "file", "files")} in folders already added, exceeds the {SupportedFiles}-file memory limit. Reduce the total file count before adding it");
        }

        if (watches - watching is { } left && directories > left)
        {
            throw new RootRegistrationException($"This folder needs more than the {Counted(left, "folder watch", "folder watches")} left from the system limit of {watches}. Increase fs.inotify.max_user_watches before adding it");
        }
    }

    /// <summary>
    /// The files the registered roots other than <paramref name="rootId"/> hold, as each was last counted, which share
    /// the service's supported number with it: every other root at a plan, and at a root's own count only the roots
    /// registered before it, so the root added last is the one refused when the roots together outgrow the number. A
    /// root not counted since the start, or whose storage cannot be read, is counted here, as nothing when it cannot be.
    /// The sum stops one past <paramref name="supported"/>.
    /// </summary>
    private long FilesHeldBeside(int? rootId, bool earlierOnly, long supported)
    {
        long held = 0;
        foreach (var root in _registry.Roots().Where(root => root.Id != rootId && !(earlierOnly && root.Id > rootId)))
        {
            long files;
            if (_roots.TryGetValue(root.Id, out var runtime) && runtime.CountedFiles >= 0)
            {
                files = runtime.CountedFiles;
            }
            else
            {
                try
                {
                    files = TreeCount.Of(root.Binding.Path, supported, directoryLimit: null).Files;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    files = 0;
                }
            }

            held = Math.Min(held + files, supported + 1);
        }

        return held;
    }

    /// <summary>
    /// Commits a planned root addition: the plan is made again at the generation it was made at, and a plan whose facts
    /// have changed fails without changing anything. The registration waits for any pass under way, and registers the
    /// storage that plan was made from rather than probing the path again, so storage swapped in at the path while it
    /// waits is never bound; every pass proves the root against those facts, and refuses storage that is not theirs.
    /// </summary>
    /// <param name="idempotencyKey">The key the addition is admitted under once; a repeat of it returns the operation as it stands.</param>
    /// <param name="payload">The request's arguments in canonical form, kept with the operation.</param>
    /// <param name="caller">The label of whoever asked, kept with the operation, or null.</param>
    /// <param name="path">The local folder the plan was made for, probed again so the plan is made again against the storage there now.</param>
    /// <param name="remoteRootId">The node identifier of the Proton folder the plan was made against.</param>
    /// <param name="planDigest">The plan's digest; a plan made again to another digest fails the addition as stale.</param>
    /// <param name="cancellationToken">
    /// Ends the addition before its root starts, with nothing registered; an admitted operation is settled as failed and
    /// the cancellation thrown on.
    /// </param>
    /// <param name="exclusions">The rules the plan was made with; the root is registered with them.</param>
    public Task<OperationRecord> AdmitAddRootAsync(string idempotencyKey, string payload, string? caller, string path, string remoteRootId, string planDigest, CancellationToken cancellationToken, IReadOnlyList<string>? exclusions = null) =>
        AdmitAdditionAsync(idempotencyKey, payload, caller, path, planDigest, exclusions ?? [],
            async (binding, token) => (await PlanAddRootAsync(binding, remoteRootId, CheckedExclusions(exclusions), token).ConfigureAwait(false)).Plan,
            (_, _) => Task.FromResult(remoteRootId),
            cancellationToken);

    /// <summary>
    /// Commits a planned root addition whose remote folder does not exist yet. The plan is made again and must match, as
    /// for any addition; only then are the folders created, through <paramref name="create"/>, which uses a folder of the
    /// name it finds rather than creating a second. The created folder is then held to the rules an existing folder is
    /// held to at its plan, that no root maps it already and that it lies inside and holds no root's folder, and the root
    /// is registered against it. A folder Proton refuses or a link that fails leaves the operation failed, with nothing
    /// registered and any folder already created left in place for the next plan to find.
    /// </summary>
    /// <param name="idempotencyKey">The key the addition is admitted under once; a repeat of it returns the operation as it stands.</param>
    /// <param name="payload">The request's arguments in canonical form, kept with the operation.</param>
    /// <param name="caller">The label of whoever asked, kept with the operation, or null.</param>
    /// <param name="path">The local folder the plan was made for, probed again so the plan is made again against the storage there now.</param>
    /// <param name="under">The node identifier of the Proton folder the plan was made to create the folders beneath.</param>
    /// <param name="names">The names of the folders to create, each inside the one before, as the plan was made with.</param>
    /// <param name="create">Creates the folders and returns the node identifier of the last, the root's remote folder.</param>
    /// <param name="planDigest">The plan's digest; a plan made again to another digest fails the addition as stale.</param>
    /// <param name="cancellationToken">
    /// Ends the addition before its root starts, with nothing registered and any folder already created left in place; an
    /// admitted operation is settled as failed and the cancellation thrown on.
    /// </param>
    /// <param name="exclusions">The rules the plan was made with; the root is registered with them.</param>
    public Task<OperationRecord> AdmitAddRootInNewFolderAsync(string idempotencyKey, string payload, string? caller, string path, string under, IReadOnlyList<string> names, Func<CancellationToken, Task<string>> create, string planDigest, CancellationToken cancellationToken, IReadOnlyList<string>? exclusions = null) =>
        AdmitAdditionAsync(idempotencyKey, payload, caller, path, planDigest, exclusions ?? [],
            async (binding, token) => (await PlanAddRootInNewFolderAsync(binding, under, names, CheckedExclusions(exclusions), token).ConfigureAwait(false)).Plan,
            async (binding, token) =>
            {
                var created = await create(token).ConfigureAwait(false);
                _registry.RefuseConflicts(binding, created);
                await RefuseNestedRemoteFoldersAsync(created, token).ConfigureAwait(false);
                return created;
            },
            cancellationToken);

    /// <summary>
    /// The commit both kinds of addition share: admitted once under its key, the plan made again against the storage at
    /// the path and compared with the plan's digest, the remote folder settled, then the root registered between passes
    /// with <paramref name="exclusions"/>, which the plan made again has already checked.
    /// </summary>
    private async Task<OperationRecord> AdmitAdditionAsync(string idempotencyKey, string payload, string? caller, string path, string planDigest, IReadOnlyList<string> exclusions,
        Func<LocalRootBinding, CancellationToken, Task<JsonObject>> replan, Func<LocalRootBinding, CancellationToken, Task<string>> remoteFolder, CancellationToken cancellationToken)
    {
        await _admissions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var admission = _journal.Operations.Admit("add_root", ServiceScope, idempotencyKey, payload, caller, expectedGeneration: null, Time.GetUtcNow());
            if (!admission.IsNew)
            {
                return admission.Operation;
            }

            var operationId = admission.Operation.OperationId;
            try
            {
                LocalRootBinding binding;
                try
                {
                    binding = Bind(path);
                    var plan = await replan(binding, cancellationToken).ConfigureAwait(false);
                    plan["generation"] = admission.Operation.Generation - 1;
                    if (Digest(plan) != planDigest)
                    {
                        return Settle(operationId, OperationState.Failed, "stale_plan: Something changed while you were confirming. Add the folder again");
                    }
                }
                catch (RootRegistrationException exception)
                {
                    return Settle(operationId, OperationState.Failed, $"stale_plan: The folder couldn't be added: {exception.Message}");
                }

                string remoteRootId;
                try
                {
                    remoteRootId = await remoteFolder(binding, cancellationToken).ConfigureAwait(false);
                }
                catch (RootRegistrationException exception)
                {
                    return Settle(operationId, OperationState.Failed, $"refused: The folder couldn't be added: {exception.Message}");
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    return Settle(operationId, OperationState.Failed, $"remote_folder_not_created: Couldn't create the folder in Proton Drive: {exception.Message}");
                }

                await _passing.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var root = await RegisterAsync(binding, remoteRootId, cancellationToken, operationId, exclusions).ConfigureAwait(false);
                    return Settle(operationId, OperationState.Completed, RootLifecycle.Added(root));
                }
                catch (RootRegistrationException exception)
                {
                    return Settle(operationId, OperationState.Failed, $"refused: The folder couldn't be added: {exception.Message}");
                }
                finally
                {
                    _passing.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // Whatever the cancellation reached was undone, so the operation is settled rather than left waiting.
                Settle(operationId, OperationState.Failed, "cancelled: Adding the folder was cancelled. No folder was added");
                throw;
            }
        }
        finally
        {
            _admissions.Release();
        }
    }

    /// <summary>
    /// The plan for removing a root: what it is, where it points, and what it still holds that stays behind in its folder,
    /// with the digest a commit checks again. Planning changes nothing.
    /// </summary>
    /// <remarks>
    /// A registered root that could not be started can be removed too; its recovery area cannot be read without a
    /// runtime, so its plan says so rather than listing none.
    /// </remarks>
    /// <exception cref="RootRegistrationException">No registered root has the identifier.</exception>
    public (JsonObject Plan, string Digest) PlanRemoveRoot(int rootId)
    {
        var running = _roots.TryGetValue(rootId, out var runtime);
        var root = running
            ? runtime!.Root
            : _unstarted.ContainsKey(rootId) ? _registry.Roots().SingleOrDefault(candidate => candidate.Id == rootId) : null;
        if (root is null)
        {
            throw new RootRegistrationException($"No synced folder has the number {rootId}");
        }

        var status = _latest.TryGetValue(rootId, out var latest) ? latest : null;
        var plan = new JsonObject
        {
            ["root_id"] = rootId,
            ["generation"] = _journal.Operations.Generation(rootId),
            ["path"] = root.Binding.Path,
            ["remote_root_id"] = root.RemoteRootId,
            ["epoch"] = root.Epoch,
            ["state"] = status?.State.ToString() ?? "NotPassed",
            ["failing_items"] = status?.Failures.Count ?? 0,
            ["recovery_entries"] = running && ReadableRecoveryEntries(runtime!) is { } entries ? new JsonArray([.. entries.Select(id => (JsonNode)id)]) : null,
            ["open_conflicts"] = new JsonArray([.. _journal.Conflicts.Open(rootId).Select(conflict => conflict.OriginalPath).Order(StringComparer.Ordinal).Select(path => (JsonNode)path)]),
            ["kept"] = "The local folder, its kept copies and the Proton Drive folder stay as they are. Only sync stops",
        };
        if (!running)
        {
            plan["recovery_entries_unread"] = "This folder isn't running, so its kept copies weren't checked. They stay in the folder";
        }
        else if (plan["recovery_entries"] is null)
        {
            plan["recovery_entries_unread"] = "Couldn't read this folder's kept copies, so they aren't listed. They stay in the folder";
        }

        return (plan, Digest(plan));
    }

    /// <summary>
    /// Commits a planned root removal: the plan is made again at the generation it was made at, and a plan whose facts
    /// have changed fails without changing anything. The removal waits for any pass under way.
    /// </summary>
    public async Task<OperationRecord> AdmitRemoveRootAsync(int rootId, string idempotencyKey, string payload, string? caller, string planDigest, CancellationToken cancellationToken)
    {
        await _admissions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_roots.ContainsKey(rootId) && !_unstarted.ContainsKey(rootId) && _journal.Operations.ByKey(idempotencyKey) is null)
            {
                throw new AdmissionRefusedException("unknown_root", $"No synced folder has the number {rootId}");
            }

            var admission = _journal.Operations.Admit("remove_root", rootId, idempotencyKey, payload, caller, expectedGeneration: null, Time.GetUtcNow());
            if (!admission.IsNew)
            {
                return admission.Operation;
            }

            var operationId = admission.Operation.OperationId;
            try
            {
                var (plan, _) = PlanRemoveRoot(rootId);
                plan["generation"] = admission.Operation.Generation - 1;
                if (Digest(plan) != planDigest)
                {
                    return Settle(operationId, OperationState.Failed, "stale_plan: Something changed while you were confirming. Remove the folder again");
                }
            }
            catch (RootRegistrationException exception)
            {
                return Settle(operationId, OperationState.Failed, $"stale_plan: The folder couldn't be removed: {exception.Message}");
            }

            await _passing.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (retired, stopProblem) = await RetireAsync(rootId, operationId).ConfigureAwait(false);
                EndSuppressionsOutsideMappings();
                return Settle(operationId, OperationState.Completed, RootLifecycle.Removed(retired) + (stopProblem is null ? string.Empty : $"; {stopProblem}"));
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

    private static LocalRootBinding Bind(string path)
    {
        try
        {
            return LocalRootBinding.Probe(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LocalRootException)
        {
            throw new RootRegistrationException($"Can't sync the folder at {path}: {exception.Message}", exception);
        }
    }

    private static string Digest(JsonObject plan) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plan.ToJsonString())));

    /// <summary>The root's recovery entries, or null when its folder or its recovery area cannot be read, as when its storage is missing.</summary>
    private static string[]? ReadableRecoveryEntries(RootRuntime runtime)
    {
        try
        {
            return runtime.Local.Recoveries.Entries().Select(entry => entry.Id).Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FileSystemClientException<long>)
        {
            return null;
        }
    }

    private OperationRecord Settle(string operationId, OperationState state, string result)
    {
        _journal.Operations.SetState(operationId, state, result, Time.GetUtcNow());
        return _journal.Operations.Find(operationId)!;
    }

    /// <summary>
    /// Stops a root and retires it. The engine host and watcher are disposed first, which changes nothing durable; the
    /// retirement that follows is the removal taking effect, completed by <see cref="RootLifecycle.Remove"/>.
    /// </summary>
    private async Task<(RetiredRoot Retired, string? StopProblem)> RetireAsync(int rootId, string removalOperationId)
    {
        string? stopProblem = null;
        if (_roots.TryRemove(rootId, out var runtime))
        {
            stopProblem = await StopRuntimeAsync(runtime).ConfigureAwait(false);
        }

        _unstarted.TryRemove(rootId, out _);
        _latest.TryRemove(rootId, out _);
        Step?.Invoke("remove:stopped");
        return (_lifecycle.Remove(rootId, removalOperationId), stopProblem);
    }

    /// <summary>
    /// How the account of a root's stop begins when a part of it could not be released, so a reader of the lifecycle log
    /// recognises an unclean stop by this text alone.
    /// </summary>
    internal const string UncleanStop = "Some sync components couldn't stop cleanly";

    /// <summary>
    /// Disposes a root's engine host, watcher, baseline store and verifier's place, releasing each even when one before
    /// it fails, because a root being stopped must not keep a watch or a database open for want of another's release.
    /// Returns what failed to stop cleanly, beginning with <see cref="UncleanStop"/>, or null.
    /// </summary>
    /// <remarks>
    /// A step of the root's walk in flight is cancelled and waited for first, so the place is never closed under it, and
    /// the step gate stays held, so no later step begins on the stopped root.
    /// </remarks>
    private static async Task<string?> StopRuntimeAsync(RootRuntime runtime)
    {
        await runtime.WalkStop.CancelAsync().ConfigureAwait(false);
        await runtime.StepGate.WaitAsync().ConfigureAwait(false);
        List<string>? failures = null;
        try
        {
            await runtime.Host.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            (failures ??= []).Add($"sync component: {exception.Message}");
        }

        foreach (var (part, release) in new (string, Action)[] { ("folder watcher", runtime.LocalEvents.Dispose), ("saved file comparison data", runtime.Baselines.Dispose), ("saved background-check progress", () => runtime.Verifier?.Place.Dispose()) })
        {
            try
            {
                release();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                (failures ??= []).Add($"{part}: {exception.Message}");
            }
        }

        return failures is null ? null : $"{UncleanStop}: {string.Join("; ", failures)}";
    }
}
