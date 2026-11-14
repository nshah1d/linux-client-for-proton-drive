using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Local;
using DriveLinux.Service.Remote;
using DriveLinux.Sync;

namespace DriveLinux.Service.Control;

/// <summary>
/// The remote folder a request names, by its path from My files in remote_path, by the name of a folder shared with
/// the account in shared_name, or as My files itself in my_files: its identity; or, for a path that runs past the
/// folders that exist, the deepest live folder it reaches and the names still to be created beneath it; or why it is
/// refused. A shared folder is never created, so a share that does not answer has neither an identity nor names to
/// create.
/// </summary>
internal sealed record RemoteFolderTarget(string? RemoteRootId, string? Under, IReadOnlyList<string> Create, string? Refusal);

/// <summary>Finds the remote folder a request to add a root names.</summary>
internal delegate Task<RemoteFolderTarget> RemoteFolderResolver(JsonObject arguments, CancellationToken cancellationToken);

/// <summary>Creates folders beneath a live folder, each inside the one before, and answers the last one's identity.</summary>
internal delegate Task<string> RemoteFolderCreator(string under, IReadOnlyList<string> names, CancellationToken cancellationToken);

/// <summary>
/// The control operations over one running driver. Inspection reads the registry, the journal and each root's latest
/// status and changes nothing; it reports what the last pass found and never runs a pass to answer. Pause, resume,
/// reconcile, cancel, the recovery actions and a planned rebind are admitted operations: each needs an idempotency key, is
/// recorded with the canonical form of its arguments before it takes effect, and is answered with the operation as it
/// stands, accepted unless it failed. Listing a root's Trash and planning a purge read Proton and change nothing; the
/// actions on Proton's Trash are admitted operations too, and a minted purge ticket is returned in the answer alone.
/// Adding and removing a root are a plan, which changes nothing, and an admitted commit against the plan's digest; a
/// root to add names its remote folder by its path from My files, by the name of a folder shared with the account, or
/// as My files itself, which the resolver turns into the folder's identity. A path from My files that runs past the
/// folders that exist is planned as the folders to create, and the commit creates them, as a client pushing a folder to
/// Proton does, before the root is registered. A root to add may carry exclusion rules, which are part of its plan and
/// are registered with it, so its first pass already leaves out what they name. A root's exclusion rules are read as
/// they stand and replaced by an
/// admitted operation that takes effect between passes; the service's bandwidth limits likewise, taking effect at once.
/// A diagnostics export is written from the same reads, redacted, into the service's own directory. Signing out is an
/// admitted operation in the service's scope that ends the session the service holds. A request that changes state and
/// has not settled within <see cref="AnswerWithin"/> is answered as still working, and asking again with its key follows it.
/// </summary>
internal sealed class DriverControl(SyncDriver driver, RemoteFolderResolver? resolveRemote = null, DiagnosticsExport? diagnostics = null, IAccountReader? account = null, IRemoteDrive? remote = null, ISessionEnder? session = null, ISessionState? sessionState = null, RemoteFolderCreator? createRemote = null) : IControlHandler
{
    private static readonly HashSet<string> HeardWhenEveryPlaceIsTaken = new(StringComparer.Ordinal) { "pause", "resume", "cancel", "sign_out" };

    private readonly RuntimeMetrics _runtime = new(TimeProvider.System);

    private readonly ConcurrentDictionary<string, Lazy<Task<ControlResponse>>> _working = new(StringComparer.Ordinal);

    // Settled requests in the order they settled, which is the order they are forgotten.
    private readonly ConcurrentQueue<(string Entry, long SettledAt, long Bytes)> _settled = new();

    private long _outcomeBytes;

    /// <summary>
    /// How long a request that changes state is waited on before it is answered as still working. The app allows each
    /// request ten seconds, so a caller always hears back; work that settles sooner is answered with its outcome.
    /// </summary>
    internal TimeSpan AnswerWithin { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a settled request's outcome is kept under its key, so a caller asking again after it settles hears it.</summary>
    internal TimeSpan OutcomeKept { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The most settled outcomes held at once, oldest forgotten first, so what a caller can leave behind in memory does not
    /// follow how many keys it invents. Asking again after that runs the request again, which an admission answers with
    /// the operation as it stands.
    /// </summary>
    internal int MostOutcomesKept { get; init; } = 4096;

    /// <summary>
    /// The most bytes of settled outcomes held at once, oldest forgotten first. An outcome can carry what its request sent,
    /// a refused path among it, so a bound on their number alone would still follow what a caller sends.
    /// </summary>
    internal long MostOutcomeBytesKept { get; init; } = 16 * 1024 * 1024;

    /// <summary>The bytes of the settled outcomes held, as each would be written to a caller.</summary>
    internal long OutcomeBytesHeld => Interlocked.Read(ref _outcomeBytes);

    /// <summary>
    /// The most requests being worked on at once under their keys, past which a new one is refused unless it is one of
    /// <see cref="HeardWhenEveryPlaceIsTaken"/>, which stop work. Each holds what it was sent for as long as its work runs,
    /// and only the connection limit would otherwise bound how many begin.
    /// </summary>
    internal int MostWorking { get; init; } = 256;

    /// <summary>How long a plan asked for with no key is given, inside the half minute a command waits for this answer.</summary>
    internal TimeSpan KeylessPlanWithin { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>How long a Trash listing or a purge plan asked for with no key is given: as long as a command waits for it, past which nobody is listening.</summary>
    internal TimeSpan KeylessListingWithin { get; init; } = Protocol.AnswerWait("trash");

    /// <summary>How long a read of the account or the shares is given: as long as a command waits for it. Neither has a key to be followed by, so otherwise each would hold its connection for as long as Proton takes.</summary>
    internal TimeSpan KeylessReadWithin { get; init; } = Protocol.AnswerWait("account");

    /// <summary>The longest key a held request is kept under, which must not follow the arguments it came with.</summary>
    internal int LongestHeldKey => _working.Keys.Select(key => key.Length).DefaultIfEmpty().Max();

    /// <summary>How many requests are held under their keys, being worked on or settled.</summary>
    internal int OutcomesHeld => _working.Count;

    public async Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken cancellationToken) =>
        request.Operation switch
        {
            "rebind" => await WithinDeadlineAsync(request, () => RebindAsync(request, cancellationToken)).ConfigureAwait(false),
            "trash" => await WithinDeadlineAsync(request, () => TrashAsync(request, cancellationToken)).ConfigureAwait(false),
            "plan_purge" => await WithinDeadlineAsync(request, () => PlanPurgeAsync(request, cancellationToken)).ConfigureAwait(false),
            "plan_add_root" => await WithinDeadlineAsync(request, () => PlanAddRootAsync(request, cancellationToken)).ConfigureAwait(false),
            "add_root" => await WithinDeadlineAsync(request, () => AddRootAsync(request, cancellationToken)).ConfigureAwait(false),
            "remove_root" => await WithinDeadlineAsync(request, () => RemoveRootAsync(request, cancellationToken)).ConfigureAwait(false),
            "set_exclusions" => await WithinDeadlineAsync(request, () => SetExclusionsAsync(request, cancellationToken)).ConfigureAwait(false),
            "set_bandwidth" => await WithinDeadlineAsync(request, () => SetBandwidthAsync(request, cancellationToken)).ConfigureAwait(false),
            "account" => await AccountAsync(request, cancellationToken).ConfigureAwait(false),
            "shares" => await SharesAsync(request, cancellationToken).ConfigureAwait(false),
            "sign_out" => await WithinDeadlineAsync(request, () => SignOutAsync(request, cancellationToken)).ConfigureAwait(false),
            _ when SyncDriver.TrashRecoveryKinds.Contains(request.Operation) => await WithinDeadlineAsync(request, () => AdmitTrashRecoveryAsync(request, cancellationToken)).ConfigureAwait(false),
            "pause" or "resume" or "reconcile" or "cancel" or "export_recovery" or "discard_recovery" or "resolve_conflict" =>
                await WithinDeadlineAsync(request, () => Task.Run(() => Admit(request), cancellationToken)).ConfigureAwait(false),
            _ => Handle(request),
        };

    /// <summary>
    /// Runs a request that changes state at most once for its idempotency key, operation and arguments, and answers within
    /// <see cref="AnswerWithin"/>: with its outcome when it settles in time, and otherwise as accepted with the state
    /// <c>working</c>. Adding, removing or rebinding a root waits for the pass under way, and an admitted operation waits
    /// for the one before it and is carried out as it is admitted, an export copying every kept file, so any of them can
    /// outlast a caller's deadline. The work goes on whether or not anyone asks: the same request asked again waits on the
    /// same work and, once it has settled, hears its outcome for <see cref="OutcomeKept"/>, after which it runs again,
    /// which an admission under the same key answers with the operation as it stands. A request without a key is answered
    /// once its work is done, since only a key can be asked about again.
    /// </summary>
    private async Task<ControlResponse> WithinDeadlineAsync(ControlRequest request, Func<Task<ControlResponse>> work)
    {
        if (string.IsNullOrEmpty(request.IdempotencyKey))
        {
            return await work().ConfigureAwait(false);
        }

        ForgetSettled();

        // The operation and its arguments are part of the entry, so a different request under a key already in use runs
        // its own work, which the journal's admission refuses as it would at any time. The digest stands for them, so an
        // entry costs the same whatever arguments it came with.
        var entry = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{request.Operation}\n{request.IdempotencyKey}\n{Canonical(request.Arguments)}")));

        // What stops work has to be heard when the work has taken every place, and it holds a place only for as long as it
        // takes to be carried out, where an export or a discard can outlast its caller.
        if (!_working.ContainsKey(entry) && _working.Count - _settled.Count >= MostWorking && !HeardWhenEveryPlaceIsTaken.Contains(request.Operation))
        {
            return Protocol.Refused(request.RequestId, "too_many_working", $"The service is handling {MostWorking} requests. Try again when some have finished");
        }

        var outcome = _working.GetOrAdd(entry, _ => new Lazy<Task<ControlResponse>>(() => KeepOutcomeAsync(entry, work))).Value;
        if (await Task.WhenAny(outcome, Task.Delay(AnswerWithin, driver.Time)).ConfigureAwait(false) == outcome)
        {
            return await outcome.ConfigureAwait(false) with { RequestId = request.RequestId };
        }

        return new ControlResponse(Protocol.Version, request.RequestId, ResultClass.Accepted, new JsonObject
        {
            ["state"] = "working",
            ["idempotency_key"] = request.IdempotencyKey,
        });
    }

    /// <summary>
    /// Runs a request's work, then keeps its outcome under its entry for <see cref="OutcomeKept"/>. What is kept carries no
    /// request identity, since every answer is given the identity of the request it answers.
    /// </summary>
    private async Task<ControlResponse> KeepOutcomeAsync(string entry, Func<Task<ControlResponse>> work)
    {
        // Yielding first means the entry is stored before the work can finish and schedule its own removal.
        await Task.Yield();
        long bytes = 0;
        try
        {
            var outcome = await work().ConfigureAwait(false) with { RequestId = string.Empty };
            bytes = JsonSerializer.Serialize(outcome, Protocol.Json).Length;
            return outcome;
        }
        finally
        {
            Interlocked.Add(ref _outcomeBytes, bytes);
            _settled.Enqueue((entry, driver.Time.GetTimestamp(), bytes));
            ForgetSettled();
        }
    }

    /// <summary>Forgets every settled outcome past its time, past the number held or past the bytes held, oldest first.</summary>
    private void ForgetSettled()
    {
        while (_settled.TryPeek(out var oldest)
            && (_settled.Count > MostOutcomesKept || OutcomeBytesHeld > MostOutcomeBytesKept || driver.Time.GetElapsedTime(oldest.SettledAt) >= OutcomeKept)
            && _settled.TryDequeue(out var settled))
        {
            Interlocked.Add(ref _outcomeBytes, -settled.Bytes);
            _working.TryRemove(settled.Entry, out _);
        }
    }

    private ControlResponse Handle(ControlRequest request) =>
        request.Operation switch
        {
            "version" => Completed(request, new JsonObject
            {
                ["protocol"] = Protocol.Version,
                ["service"] = typeof(DriverControl).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            }),
            "roots" => Completed(request, Serialize(driver.Registry.Roots().Select(root => new
            {
                root.Id,
                root.Binding.Path,
                root.RemoteRootId,
                root.Paused,
                root.Epoch,
            }))),
            "status" => Completed(request, Serialize(driver.LatestStatuses())),
            "session" => sessionState is null
                ? Protocol.Refused(request.RequestId, "unsupported", "This service holds no session")
                : Completed(request, new JsonObject { ["signed_in"] = sessionState.Ended is null, ["reason"] = sessionState.Ended }),
            "runtime" => Completed(request, _runtime.Read(request.Arguments?["collect"] is JsonValue collect && collect.TryGetValue<bool>(out var full) && full)),
            "work" => Completed(request, WorkReport()),
            "activity" => Completed(request, Serialize(driver.Activity())),
            "conflicts" => Completed(request, Serialize(driver.Registry.Roots().SelectMany(root => driver.Journal.Conflicts.Open(root.Id)))),
            "quarantines" => Completed(request, Serialize(driver.Registry.Roots().SelectMany(root => driver.Journal.Quarantines.OfRoot(root.Id)))),
            "operation" => ReadOperation(request),
            "operations" => RootId(request) is { } root
                ? Completed(request, Serialize(driver.Journal.Operations.OfRoot(root)))
                : InvalidArguments(request, "root_id is required"),
            "recovery" => RootId(request) is { } recoveryRoot
                ? Completed(request, Serialize(driver.LocalClient(recoveryRoot).Recoveries.Entries()))
                : InvalidArguments(request, "root_id is required"),
            "plan_rebind" => PlanRebind(request),
            "plan_remove_root" => PlanRemoveRoot(request),
            "retired_roots" => Completed(request, Serialize(driver.RetiredRoots())),
            "exclusions" => Exclusions(request),
            "export_diagnostics" => ExportDiagnostics(request),
            "bandwidth" => Completed(request, new JsonObject
            {
                ["upload_bytes_per_second"] = driver.Bandwidth.Upload.BytesPerSecond,
                ["download_bytes_per_second"] = driver.Bandwidth.Download.BytesPerSecond,
            }),
            _ => Protocol.Refused(request.RequestId, "unknown_operation", $"There is no operation named {request.Operation}"),
        };

    /// <summary>Arguments with every object's properties in ordinal order, so equal requests have equal digests.</summary>
    internal static string Canonical(JsonNode? node) => Sort(node)?.ToJsonString() ?? "{}";

    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create(pair.Key, Sort(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Sort).ToArray()),
        _ => node?.DeepClone(),
    };

    private static int? RootId(ControlRequest request) =>
        request.Arguments?["root_id"] is JsonValue value && value.TryGetValue<int>(out var id) && id >= 0 ? id : null;

    /// <summary>A text argument, or null when it is absent or of any other JSON type, which the caller refuses as invalid arguments.</summary>
    private static string? Text(ControlRequest request, string name) =>
        request.Arguments?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static ControlResponse InvalidArguments(ControlRequest request, string message) =>
        Protocol.Refused(request.RequestId, "invalid_arguments", message);

    /// <summary>
    /// Reads the staleness fence: no precondition when <c>expected_generation</c> is absent or null, the generation when it
    /// is a whole number, and false for any other value, so a fence sent in the wrong form is refused rather than read as
    /// no fence at all.
    /// </summary>
    private static bool TryExpectedGeneration(ControlRequest request, out long? expected)
    {
        expected = null;
        switch (request.Arguments?["expected_generation"])
        {
            case null:
                return true;
            case JsonValue value when value.TryGetValue<long>(out var generation):
                expected = generation;
                return true;
            default:
                return false;
        }
    }

    private const string GenerationNotWhole = "expected_generation must be a whole number";

    private ControlResponse ReadOperation(ControlRequest request)
    {
        var id = Text(request, "operation_id");
        return id is null
            ? InvalidArguments(request, "operation_id is required")
            : driver.Journal.Operations.Find(id) is { } operation
                ? Completed(request, Serialize(operation))
                : Protocol.Refused(request.RequestId, "unknown_operation_id", "No operation has that identity");
    }

    private ControlResponse Admit(ControlRequest request)
    {
        if (!TryRootChange(request, out var change, out var refusal))
        {
            return refusal;
        }

        if (request.Operation == "cancel" && request.Arguments?["operation_id"] is null)
        {
            return InvalidArguments(request, "operation_id is required");
        }

        try
        {
            return Admitted(request, driver.Admit(request.Operation, change.Root, change.Key, Canonical(request.Arguments), request.Caller, change.Expected));
        }
        catch (AdmissionRefusedException exception)
        {
            return Protocol.Refused(request.RequestId, exception.Code, exception.Message);
        }
    }

    /// <summary>The idempotency key a change is admitted under, or the refusal of a change sent without one.</summary>
    private static bool TryKey(ControlRequest request, [NotNullWhen(true)] out string? key, [NotNullWhen(false)] out ControlResponse? keyless)
    {
        key = string.IsNullOrEmpty(request.IdempotencyKey) ? null : request.IdempotencyKey;
        keyless = key is null ? Protocol.Refused(request.RequestId, "idempotency_key_required", $"{request.Operation} changes state, so it needs an idempotency key") : null;
        return key is not null;
    }

    /// <summary>What an admitted change to one root carries: its idempotency key, the root and the staleness fence, if any.</summary>
    private sealed record RootChange(string Key, int Root, long? Expected);

    /// <summary>
    /// Reads a change to one root, refusing in this order a change with no idempotency key, with no root, or with a
    /// staleness fence that is not a whole number.
    /// </summary>
    private static bool TryRootChange(ControlRequest request, [NotNullWhen(true)] out RootChange? change, [NotNullWhen(false)] out ControlResponse? refusal)
    {
        change = null;
        if (!TryKey(request, out var key, out refusal))
        {
            return false;
        }

        if (RootId(request) is not { } root)
        {
            refusal = InvalidArguments(request, "root_id is required");
            return false;
        }

        if (!TryExpectedGeneration(request, out var expected))
        {
            refusal = InvalidArguments(request, GenerationNotWhole);
            return false;
        }

        change = new RootChange(key, root, expected);
        return true;
    }

    /// <summary>An admitted operation's answer: accepted while it stands or once it completed, failed when it failed.</summary>
    private static ControlResponse Admitted(ControlRequest request, OperationRecord operation) =>
        new(Protocol.Version, request.RequestId, operation.State == OperationState.Failed ? ResultClass.Failed : ResultClass.Accepted, Serialize(operation));

    /// <summary>
    /// Answers a change with the operation its admission records, or with the admission's refusal. The admission is
    /// started inside the guard, so a refusal it raises before its first wait is answered the same way.
    /// </summary>
    private static async Task<ControlResponse> AdmissionAsync(ControlRequest request, Func<Task<OperationRecord>> admit)
    {
        try
        {
            return Admitted(request, await admit().ConfigureAwait(false));
        }
        catch (AdmissionRefusedException exception)
        {
            return Protocol.Refused(request.RequestId, exception.Code, exception.Message);
        }
    }

    private ControlResponse PlanRebind(ControlRequest request)
    {
        var path = Text(request, "path");
        if (RootId(request) is not { } root || path is null)
        {
            return InvalidArguments(request, "root_id and path are required");
        }

        try
        {
            var (plan, digest) = driver.PlanRebind(root, path);
            return Completed(request, new JsonObject { ["plan"] = plan, ["digest"] = digest });
        }
        catch (RootRegistrationException refusal)
        {
            return Protocol.Refused(request.RequestId, "rebind_refused", refusal.Message);
        }
    }

    private async Task<ControlResponse> RebindAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (!TryKey(request, out var key, out var keyless))
        {
            return keyless;
        }

        var path = Text(request, "path");
        var digest = Text(request, "plan_digest");
        if (RootId(request) is not { } root || path is null || digest is null)
        {
            return InvalidArguments(request, "root_id, path and plan_digest are required");
        }

        return await AdmissionAsync(request, () => driver.AdmitRebindAsync(root, key, Canonical(request.Arguments), request.Caller, path, digest, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>The arguments that each name a root's remote folder, of which a root to add gives exactly one.</summary>
    private static readonly string[] FolderNamings = ["remote_path", "shared_name", "my_files"];

    /// <summary>
    /// The local path and the remote folder a root to add names, its identity or the folders to create for it, the
    /// exclusion rules it is to be registered with, or the refusal that stops it. The folder is named by exactly one of
    /// remote_path, shared_name or my_files; my_files must be true, so the top of the Drive is only ever chosen by name
    /// and never reached by an empty or missing path.
    /// </summary>
    private async Task<(string? Path, RemoteFolderTarget? Target, IReadOnlyList<string> Rules, ControlResponse? Refusal)> RootToAddAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        var path = Text(request, "path");
        var naming = FolderNamings.Count(name => request.Arguments?[name] is not null);
        var myFiles = request.Arguments?["my_files"];
        if (path is null || naming != 1 || request.Arguments is null || (myFiles is not null && !(myFiles is JsonValue flag && flag.TryGetValue<bool>(out var chosen) && chosen)))
        {
            return (null, null, [], InvalidArguments(request, "path and exactly one of remote_path, shared_name or my_files set to true are required"));
        }

        IReadOnlyList<string> rules = [];
        if (request.Arguments["rules"] is { } given)
        {
            if (given is not JsonArray list || list.Any(rule => rule is not JsonValue value || !value.TryGetValue<string>(out _)))
            {
                return (null, null, [], InvalidArguments(request, "rules, when given, is a list of patterns"));
            }

            try
            {
                rules = ExclusionRules.Parse(list.Select(rule => rule!.GetValue<string>())).Patterns;
            }
            catch (ExclusionRuleException exception)
            {
                return (null, null, [], Protocol.Refused(request.RequestId, "invalid_rule", exception.Message));
            }
        }

        if (resolveRemote is null)
        {
            return (null, null, [], Protocol.Refused(request.RequestId, "remote_unavailable", "This service cannot look up remote folders"));
        }

        var target = await resolveRemote(request.Arguments, cancellationToken).ConfigureAwait(false);
        if (target.Refusal is { } reason)
        {
            return (null, null, [], Protocol.Refused(request.RequestId, "remote_folder_refused", reason));
        }

        return target.RemoteRootId is not null || (target is { Under: not null, Create.Count: > 0 } && createRemote is not null)
            ? (path, target, rules, null)
            : (null, null, [], Protocol.Refused(request.RequestId, "remote_folder_not_found", "Couldn't find a single available folder at that Proton Drive path or shared name"));
    }

    /// <summary>
    /// Plans an addition. A plan reads Proton and counts the folder, which on a whole machine outlasts a request's deadline,
    /// so one asked for with a key is followed by it. One with no key can never be asked about again and would hold its
    /// connection for as long as Proton takes, so it is given up after <see cref="KeylessPlanWithin"/>.
    /// </summary>
    private async Task<ControlResponse> PlanAddRootAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (string.IsNullOrEmpty(request.IdempotencyKey))
        {
            bounded.CancelAfter(KeylessPlanWithin);
        }

        try
        {
            var (path, target, rules, refusal) = await RootToAddAsync(request, bounded.Token).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }

            var (plan, digest) = target!.RemoteRootId is { } remoteRootId
                ? await driver.PlanAddRootAsync(path!, remoteRootId, bounded.Token, rules).ConfigureAwait(false)
                : await driver.PlanAddRootInNewFolderAsync(path!, target.Under!, target.Create, bounded.Token, rules).ConfigureAwait(false);
            return Completed(request, new JsonObject { ["plan"] = plan, ["digest"] = digest });
        }
        catch (RootRegistrationException exception)
        {
            return Protocol.Refused(request.RequestId, "add_refused", exception.Message);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Protocol.Refused(request.RequestId, "plan_timed_out", "The folder check took too long. Try again with an idempotency key to follow the same request");
        }
    }

    private async Task<ControlResponse> AddRootAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (!TryKey(request, out var key, out var keyless))
        {
            return keyless;
        }

        var digest = Text(request, "plan_digest");
        if (digest is null)
        {
            return InvalidArguments(request, "plan_digest is required");
        }

        var (path, target, rules, refusal) = await RootToAddAsync(request, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        return await AdmissionAsync(request, () => target!.RemoteRootId is { } remoteRootId
            ? driver.AdmitAddRootAsync(key, Canonical(request.Arguments), request.Caller, path!, remoteRootId, digest, cancellationToken, rules)
            : driver.AdmitAddRootInNewFolderAsync(key, Canonical(request.Arguments), request.Caller, path!, target.Under!, target.Create,
                token => createRemote!(target.Under!, target.Create, token), digest, cancellationToken, rules)).ConfigureAwait(false);
    }

    private ControlResponse PlanRemoveRoot(ControlRequest request)
    {
        if (RootId(request) is not { } root)
        {
            return InvalidArguments(request, "root_id is required");
        }

        try
        {
            var (plan, digest) = driver.PlanRemoveRoot(root);
            return Completed(request, new JsonObject { ["plan"] = plan, ["digest"] = digest });
        }
        catch (RootRegistrationException exception)
        {
            return Protocol.Refused(request.RequestId, "unknown_root", exception.Message);
        }
    }

    private async Task<ControlResponse> RemoveRootAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (!TryKey(request, out var key, out var keyless))
        {
            return keyless;
        }

        var digest = Text(request, "plan_digest");
        if (RootId(request) is not { } root || digest is null)
        {
            return InvalidArguments(request, "root_id and plan_digest are required");
        }

        return await AdmissionAsync(request, () => driver.AdmitRemoveRootAsync(root, key, Canonical(request.Arguments), request.Caller, digest, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Writes a diagnostics export from the socket's own reads and answers with its path.</summary>
    private ControlResponse ExportDiagnostics(ControlRequest request)
    {
        if (diagnostics is null)
        {
            return Protocol.Refused(request.RequestId, "unsupported", "This service writes no diagnostics export");
        }

        try
        {
            var path = diagnostics.Write(
                (operation, arguments) => Handle(new ControlRequest(Protocol.Version, request.RequestId, operation, Arguments: arguments)),
                [.. driver.Registry.Roots().Select(root => (root.Id, root.Binding.Path))]);
            return Completed(request, new JsonObject { ["path"] = path });
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Protocol.Refused(request.RequestId, "export_failed", exception.Message);
        }
    }

    private ControlResponse Exclusions(ControlRequest request)
    {
        if (RootId(request) is not { } root)
        {
            return InvalidArguments(request, "root_id is required");
        }

        try
        {
            return Completed(request, Serialize(driver.Exclusions(root)));
        }
        catch (RootRegistrationException exception)
        {
            return Protocol.Refused(request.RequestId, "unknown_root", exception.Message);
        }
    }

    private async Task<ControlResponse> SetExclusionsAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (!TryKey(request, out var key, out var keyless))
        {
            return keyless;
        }

        if (RootId(request) is not { } root || request.Arguments?["rules"] is not JsonArray rules || rules.Any(rule => rule is not JsonValue value || !value.TryGetValue<string>(out _)))
        {
            return InvalidArguments(request, "root_id and rules, a list of patterns, are required");
        }

        if (!TryExpectedGeneration(request, out var expected))
        {
            return InvalidArguments(request, GenerationNotWhole);
        }

        return await AdmissionAsync(request, () => driver.AdmitSetExclusionsAsync(root, [.. rules.Select(rule => rule!.GetValue<string>())], key, Canonical(request.Arguments), request.Caller, expected, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Answers the folders shared with the account, each marked usable as a root or with why it is not.</summary>
    private async Task<ControlResponse> SharesAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (remote is null)
        {
            return Protocol.Refused(request.RequestId, "unsupported", "This service reads no shares");
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(KeylessReadWithin);
        try
        {
            var shared = new List<RemoteEntry>();
            await foreach (var entry in remote.SharedWithMeAsync(bounded.Token).ConfigureAwait(false))
            {
                shared.Add(entry);
            }

            return Completed(request, Serialize(RemoteFolder.Shares(shared)));
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Protocol.Refused(request.RequestId, "remote_unavailable", "Proton Drive took too long to return shared folders. Try again");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return Protocol.Refused(request.RequestId, "remote_unavailable", $"Couldn't load shared folders from Proton Drive: {exception.Message}");
        }
    }

    /// <summary>
    /// Answers the signed-in account's address and storage, read from Proton at the time of asking. A session that has
    /// ended is refused as <c>signed_out</c> without asking Proton, so a caller can tell it from a read that failed.
    /// </summary>
    private async Task<ControlResponse> AccountAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (account is null)
        {
            return Protocol.Refused(request.RequestId, "unsupported", "This service reads no account");
        }

        if (sessionState?.Ended is { } ended)
        {
            return Protocol.Refused(request.RequestId, "signed_out", ended);
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(KeylessReadWithin);
        try
        {
            var summary = await account.AccountAsync(bounded.Token).ConfigureAwait(false);
            return Completed(request, new JsonObject
            {
                ["address"] = summary.Address,
                ["display_name"] = summary.DisplayName,
                ["used_bytes"] = summary.UsedBytes,
                ["max_bytes"] = summary.MaxBytes,
            });
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Protocol.Refused(request.RequestId, "account_unavailable", "Proton Drive took too long to return account details. Try again");
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or JsonException or IOException)
        {
            return Protocol.Refused(request.RequestId, "account_unavailable", $"Couldn't load account details from Proton Drive: {exception.Message}");
        }
    }

    private async Task<ControlResponse> SignOutAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (session is null)
        {
            return Protocol.Refused(request.RequestId, "unsupported", "This service holds no session to end");
        }

        if (!TryKey(request, out var key, out var keyless))
        {
            return keyless;
        }

        return await AdmissionAsync(request, () => driver.AdmitSignOutAsync(_ => session.EndSessionAsync(), key, Canonical(request.Arguments), request.Caller, cancellationToken)).ConfigureAwait(false);
    }

    private async Task<ControlResponse> SetBandwidthAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (!TryKey(request, out var key, out var keyless))
        {
            return keyless;
        }

        if (request.Arguments?["upload_bytes_per_second"] is not JsonValue upload || !upload.TryGetValue<long>(out var uploadLimit)
            || request.Arguments["download_bytes_per_second"] is not JsonValue download || !download.TryGetValue<long>(out var downloadLimit))
        {
            return InvalidArguments(request, "upload_bytes_per_second and download_bytes_per_second, each 0 for no limit, are required");
        }

        return await AdmissionAsync(request, () => driver.AdmitSetBandwidthAsync(uploadLimit, downloadLimit, key, Canonical(request.Arguments), request.Caller, cancellationToken)).ConfigureAwait(false);
    }

    private async Task<ControlResponse> TrashAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (RootId(request) is not { } root)
        {
            return InvalidArguments(request, "root_id is required");
        }

        using var bounded = ListingToken(request, cancellationToken);
        try
        {
            return Completed(request, Serialize(await driver.TrashAsync(root, bounded.Token).ConfigureAwait(false)));
        }
        catch (AdmissionRefusedException refusal)
        {
            return Protocol.Refused(request.RequestId, refusal.Code, refusal.Message);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return ListingTimedOut(request);
        }
    }

    private async Task<ControlResponse> PlanPurgeAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        var ids = request.Arguments?["node_ids"] as JsonArray;
        if (RootId(request) is not { } root || ids is null || ids.Any(id => id is not JsonValue value || !value.TryGetValue<string>(out _)))
        {
            return InvalidArguments(request, "root_id and node_ids are required");
        }

        using var bounded = ListingToken(request, cancellationToken);
        try
        {
            var (plan, digest, confirmation) = await driver.PlanPurgeAsync(root, [.. ids.Select(id => id!.GetValue<string>())], bounded.Token).ConfigureAwait(false);
            return Completed(request, new JsonObject { ["plan"] = plan, ["digest"] = digest, ["confirmation"] = confirmation });
        }
        catch (AdmissionRefusedException refusal)
        {
            return Protocol.Refused(request.RequestId, refusal.Code, refusal.Message);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return ListingTimedOut(request);
        }
    }

    /// <summary>
    /// The token a read of the whole Trash runs under. One asked for with a key answers within the deadline and is followed
    /// by it. One with no key can never be asked about again and would hold its connection for as long as Proton takes, so
    /// it ends when its caller has stopped waiting.
    /// </summary>
    private CancellationTokenSource ListingToken(ControlRequest request, CancellationToken cancellationToken)
    {
        var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (string.IsNullOrEmpty(request.IdempotencyKey))
        {
            bounded.CancelAfter(KeylessListingWithin);
        }

        return bounded;
    }

    private static ControlResponse ListingTimedOut(ControlRequest request) =>
        Protocol.Refused(request.RequestId, "listing_timed_out", "Proton Drive took too long to return Trash. Try again with an idempotency key to follow the same request");

    private async Task<ControlResponse> AdmitTrashRecoveryAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        if (!TryRootChange(request, out var change, out var refusal))
        {
            return refusal;
        }

        try
        {
            var outcome = await driver.AdmitTrashRecoveryAsync(request.Operation, change.Root, change.Key, Canonical(request.Arguments), request.Caller, change.Expected, cancellationToken).ConfigureAwait(false);
            var response = Admitted(request, outcome.Operation);
            if (outcome.Ticket is { } ticket && response.Result is JsonObject result)
            {
                result["ticket"] = ticket;
            }

            return response;
        }
        catch (AdmissionRefusedException exception)
        {
            return Protocol.Refused(request.RequestId, exception.Code, exception.Message);
        }
    }

    /// <summary>
    /// Each started root's work, in total and in its last completed pass, with the process's CPU time, which the roots
    /// share and so is not divided among them.
    /// </summary>
    private JsonObject WorkReport()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return new JsonObject
        {
            ["process_cpu_milliseconds"] = (long)process.TotalProcessorTime.TotalMilliseconds,
            ["roots"] = Serialize(driver.Work().Select(work => new
            {
                work.RootId,
                Total = WorkCounters.Named(work.Total),
                LastPass = work.LastPass is { } last ? WorkCounters.Named(last) : null,
            })),
        };
    }

    private static ControlResponse Completed(ControlRequest request, JsonNode? result) =>
        new(Protocol.Version, request.RequestId, ResultClass.Completed, result);

    private static JsonNode? Serialize<T>(T value) => JsonSerializer.SerializeToNode(value, Protocol.Json);
}
