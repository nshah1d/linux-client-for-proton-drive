using System.Globalization;
using System.Text.Json.Nodes;
using DriveLinux.Local;

namespace DriveLinux.Sync;

/// <summary>
/// The durable transitions of a root's life: registering it, withdrawing an addition that could not start, retiring it
/// on removal, binding it to other storage, and completing at every start whatever a stop left of any of them.
/// </summary>
/// <remarks>
/// <para>
/// The registry decides where a root stands. An addition takes effect when the root's row is written and a removal when
/// the row is retired; every other step, cancelling the root's operations and moving its state into the archive the row
/// names, follows from the row, so a stop between any two steps leaves the next start one deterministic thing to do, and
/// every operation the stop interrupted is settled to match.
/// </para>
/// <para>
/// Nothing here starts, stops or schedules a root's runtime, and nothing contacts the remote: the driver stops a runtime
/// before a removal and starts one after a registration, and calls these transitions in between.
/// </para>
/// </remarks>
internal sealed class RootLifecycle(string stateDirectory, RootRegistry registry, OperationJournal journal, TimeProvider time)
{
    private const string RetiredDirectory = "retired";

    /// <summary>Called after each durable step a stop can fall between, named as <see cref="SyncDriver.Step"/> describes.</summary>
    public Action<string>? Step { get; set; }

    /// <summary>The text an addition's operation is completed with.</summary>
    public static string Added(RegisteredRoot root) =>
        $"Added {root.Binding.Path} as synced folder {root.Id}, linked to Proton Drive folder {root.RemoteRootId}. Sync will first compare the files already on both sides";

    /// <summary>The text a removal's operation is completed with.</summary>
    public static string Removed(RetiredRoot root) =>
        $"Stopped syncing folder {root.Id}: {root.Path}. Local files and the Proton Drive folder were kept. Saved sync data is at {root.Archive}";

    /// <summary>
    /// Refuses a root that is, contains or lies inside the service's own state directory, where the engine's databases,
    /// the journal and the recovery of every root are kept: synchronising them would feed the client's state back into
    /// itself, and a root holding them could have them removed by a remote deletion. Both are compared by path and by where
    /// they lie on their storage, so a bind mount showing the state directory at another path is refused as well.
    /// </summary>
    /// <exception cref="RootRegistrationException">The root overlaps the state directory.</exception>
    public void RefuseTheStateDirectory(string rootPath)
    {
        static string Folder(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        var root = Folder(rootPath);
        var state = Folder(stateDirectory);
        if (root.StartsWith(state, StringComparison.Ordinal) || state.StartsWith(root, StringComparison.Ordinal)
            || (RootRegistry.Place(rootPath) is { } placement && RootRegistry.Place(stateDirectory, followLinks: true) is { } held && held.Overlaps(placement)))
        {
            throw new RootRegistrationException($"Can't sync {rootPath}: it contains, or is inside, the app's saved-data folder");
        }
    }

    /// <summary>
    /// Registers a root with its adoption pending and its exclusion rules, recording the operation adding it; the addition
    /// takes effect here.
    /// </summary>
    public RegisteredRoot Register(LocalRootBinding binding, string remoteRootId, string? operationId, IReadOnlyList<string>? exclusions = null)
    {
        var root = registry.Register(binding, remoteRootId, time.GetUtcNow(), operationId, exclusions);
        Step?.Invoke("add:registered");
        return root;
    }

    /// <summary>
    /// Retires a root registered for an addition that could not start it, recording the addition's operation, and moves
    /// whatever state it made into the archive the registry names.
    /// </summary>
    public void Withdraw(RegisteredRoot root, string? operationId)
    {
        var at = time.GetUtcNow();
        var retired = registry.Retire(root.Id, ArchiveFor(root.Id, at), at, RetiredRoot.AddFailed, operationId);
        Step?.Invoke("add:withdrawn");
        CompleteArchive(retired);
    }

    /// <summary>
    /// Retires a root whose runtime has stopped, which is the removal taking effect; then cancels its open operations
    /// other than the removal, so nothing waits on a root that no longer runs, and moves its state into its archive.
    /// </summary>
    public RetiredRoot Remove(int rootId, string removalOperationId)
    {
        var at = time.GetUtcNow();
        var retired = registry.Retire(rootId, ArchiveFor(rootId, at), at, RetiredRoot.Removed, removalOperationId);
        Step?.Invoke("remove:retired");
        CancelOperationsOf(rootId, except: removalOperationId, at);
        Step?.Invoke("remove:cancelled");
        CompleteArchive(retired);
        Step?.Invoke("remove:archived");
        return retired;
    }

    /// <summary>Binds a root to other storage under a new epoch with its adoption pending; the rebinding takes effect here.</summary>
    /// <param name="rootId">The registered root to bind.</param>
    /// <param name="binding">The storage it is bound to from now on.</param>
    /// <param name="epoch">The new epoch, unique to this rebinding, or null for a fresh one.</param>
    public RegisteredRoot Rebind(int rootId, LocalRootBinding binding, string? epoch = null)
    {
        var root = registry.Rebind(rootId, binding, epoch);
        Step?.Invoke("rebind:bound");
        return root;
    }

    /// <summary>
    /// Completes, from the registry, whatever a stop left of an addition, a removal or a rebinding, and settles each
    /// operation it interrupted to match: a retired root's state is archived and its open operations cancelled, an
    /// addition is completed when its root is registered and failed otherwise, a removal is completed when its root is
    /// retired and failed otherwise, a rebinding is completed when the root carries the epoch that rebinding gave
    /// it and failed otherwise, and a change of exclusion rules or of the bandwidth limits is completed when the registry holds what it
    /// asked for and failed otherwise. A sign-out the stop interrupted is failed: whether Proton ended the session is
    /// known only from the session itself, which status reports once the roots start.
    /// </summary>
    public void SettleAtStart()
    {
        var roots = registry.Roots();
        var retired = registry.Retired();
        var at = time.GetUtcNow();
        foreach (var root in retired)
        {
            CompleteArchive(root);
        }

        foreach (var operation in journal.Operations.Open().Where(operation => operation.State == OperationState.Accepted))
        {
            switch (operation.Kind)
            {
                case "add_root":
                    if (roots.FirstOrDefault(root => root.AddedBy == operation.OperationId) is { } added)
                    {
                        journal.Operations.SetState(operation.OperationId, OperationState.Completed, Added(added), at);
                    }
                    else
                    {
                        journal.Operations.SetState(
                            operation.OperationId,
                            OperationState.Failed,
                            retired.Any(root => root.OperationId == operation.OperationId)
                                ? "failed: Couldn't start syncing this folder. It wasn't added and nothing in it was synced"
                                : "interrupted: The service stopped before the folder was added. No folder was added. Add it again",
                            at);
                    }

                    break;

                case "remove_root":
                    if (retired.FirstOrDefault(root => root.Id == operation.RootId) is { } removed)
                    {
                        journal.Operations.SetState(operation.OperationId, OperationState.Completed, Removed(removed), at);
                    }
                    else
                    {
                        journal.Operations.SetState(operation.OperationId, OperationState.Failed, "interrupted: The service stopped before the folder was removed from sync. It is still added. Remove it again", at);
                    }

                    break;

                case "rebind":
                    // A rebinding gives the root its operation's identifier as the new epoch, so only one that took effect
                    // leaves the root carrying it; the path cannot tell, since storage swapped in at the same path is the
                    // usual reason to rebind.
                    if (roots.FirstOrDefault(root => root.Id == operation.RootId) is { } bound && bound.Epoch == operation.OperationId)
                    {
                        journal.Operations.SetState(operation.OperationId, OperationState.Completed, $"Changed the sync location to {bound.Binding.Path} (setup {bound.Epoch}). The old sync data was set aside. Sync is checking the new location", at);
                    }
                    else
                    {
                        journal.Operations.SetState(operation.OperationId, OperationState.Failed, "interrupted: The service stopped before the sync location changed. The old location was kept. Set the location again", at);
                    }

                    break;

                case "set_bandwidth":
                    var requested = JsonNode.Parse(journal.Operations.Payload(operation.OperationId) ?? "{}");
                    var limits = registry.BandwidthLimits();
                    if (requested?["upload_bytes_per_second"]?.GetValue<long>() == limits.Upload && requested?["download_bytes_per_second"]?.GetValue<long>() == limits.Download)
                    {
                        journal.Operations.SetState(operation.OperationId, OperationState.Completed, SyncDriver.BandwidthResult(limits.Upload, limits.Download), at);
                    }
                    else
                    {
                        journal.Operations.SetState(operation.OperationId, OperationState.Failed, "interrupted: The service stopped before the speed limits changed. The previous limits were kept. Set them again", at);
                    }

                    break;

                case "sign_out":
                    journal.Operations.SetState(operation.OperationId, OperationState.Failed, "interrupted: The service stopped before Proton Drive confirmed sign-out. Check the sign-in status. Signing out again is safe", at);
                    break;

                case "set_exclusions":
                    // The rules and their adoption holds commit in one registry transaction, so the registry alone says
                    // whether the change took effect.
                    var wanted = (JsonNode.Parse(journal.Operations.Payload(operation.OperationId) ?? "{}")?["rules"] as JsonArray)?
                        .Select(rule => rule?.GetValue<string>())
                        .ToArray();
                    if (wanted is not null && roots.Any(root => root.Id == operation.RootId) && registry.ExclusionPatterns(operation.RootId).SequenceEqual(wanted))
                    {
                        journal.Operations.SetState(operation.OperationId, OperationState.Completed, $"{wanted.Length} exclusion rules saved. Sync will check all files on both sides again", at);
                    }
                    else
                    {
                        journal.Operations.SetState(operation.OperationId, OperationState.Failed, "interrupted: The service stopped before the exclusions changed. The previous rules were kept. Set them again", at);
                    }

                    break;
            }
        }

        foreach (var root in retired)
        {
            CancelOperationsOf(root.Id, except: null, at);
        }
    }

    private string ArchiveFor(int rootId, DateTimeOffset at) =>
        Path.Combine(stateDirectory, RetiredDirectory, $"{rootId.ToString(CultureInfo.InvariantCulture)}-{at.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture)}");

    private void CancelOperationsOf(int rootId, string? except, DateTimeOffset at)
    {
        foreach (var open in journal.Operations.Open().Where(operation => operation.RootId == rootId && operation.OperationId != except))
        {
            journal.Operations.SetState(open.OperationId, OperationState.Cancelled, "Cancelled because the synced folder was removed. Changes already made were kept", at);
        }
    }

    /// <summary>
    /// Moves a retired root's state directory into its archive, or makes an empty archive when it has none. A move
    /// already made is left as it is, so this completes a retirement whichever step a stop interrupted. The archive is
    /// found by its name under this state directory, so a state directory restored to another path is completed in
    /// place rather than at the path it was retired under.
    /// </summary>
    private void CompleteArchive(RetiredRoot retired)
    {
        var archive = Path.Combine(stateDirectory, RetiredDirectory, Path.GetFileName(retired.Archive));
        if (Directory.Exists(archive))
        {
            return;
        }

        var source = Path.Combine(stateDirectory, "roots", retired.Id.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(Path.Combine(stateDirectory, RetiredDirectory));
        if (Directory.Exists(source))
        {
            Directory.Move(source, archive);
        }
        else
        {
            Directory.CreateDirectory(archive);
        }
    }
}
