using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DriveLinux.Local;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DriveLinux.Sync;

/// <summary>The outcome of an admitted Trash recovery operation, with the purge ticket a mint produced, which is never stored.</summary>
public sealed record RemoteRecoveryOutcome(OperationRecord Operation, string? Ticket = null);

/// <summary>
/// The recovery actions that reach Proton's Trash: listing a root's objects there, restoring one by identity, reclaiming
/// a recovery entry whose bytes are proved in Trash, restoring a remote folder into a named destination, and permanent
/// removal under a single-use ticket.
/// </summary>
/// <remarks>
/// <para>
/// Each mutating action is an admitted operation, recorded with its arguments before it acts, and acts only on what it
/// reads again at that moment: a restore refuses a path another object holds, a reclaim refuses any file whose copy is
/// not in Trash with the same bytes, and a purge deletes nothing unless its ticket's plan still describes the Trash.
/// </para>
/// <para>
/// Permanent removal is the only irreversible action, so it is the only one that needs a separate act. Planning names
/// the exact objects and the confirmation the caller must repeat; minting with that confirmation returns a ticket once,
/// which the journal keeps only as a digest, in the ticket table and in the purge's own admitted arguments alike; the
/// purge uses the ticket up whether or not it then deletes anything.
/// Nothing in synchronisation, cleanup or the other actions deletes anything for good.
/// </para>
/// </remarks>
public sealed partial class SyncDriver
{
    /// <summary>The kinds of operation admitted here, each carried out while its admission is held.</summary>
    public static readonly IReadOnlySet<string> TrashRecoveryKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "restore_trashed", "reclaim_recovery", "restore_to", "mint_purge_ticket", "purge",
    };

    /// <summary>
    /// The waits before each further try of a restore's step, a folder's listing or a file's download, that failed with a
    /// code saying nothing about its object; their count is the most tries made after the first.
    /// </summary>
    internal IReadOnlyList<TimeSpan> RestoreRetryWaits { get; set; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>The objects of a root in Proton's Trash.</summary>
    /// <exception cref="AdmissionRefusedException">The root is not running, or its remote has no Trash operations.</exception>
    public async Task<IReadOnlyList<TrashedObject>> TrashAsync(int rootId, CancellationToken cancellationToken) =>
        await TrashOf(Runtime(rootId)).ListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The plan for deleting objects in a root's Trash for good: the exact objects as Trash lists them, the confirmation a
    /// mint must repeat, and the plan's digest. Planning changes nothing.
    /// </summary>
    /// <exception cref="AdmissionRefusedException">An object is not in the root's Trash, or none is named.</exception>
    public async Task<(JsonObject Plan, string Digest, string Confirmation)> PlanPurgeAsync(int rootId, IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        var (plan, digest) = await PurgePlanAsync(Runtime(rootId), nodeIds, cancellationToken).ConfigureAwait(false)
            ?? throw new AdmissionRefusedException("stale_target", "Every selected item must be in this synced folder's Trash");
        return (plan, digest, Confirmation(nodeIds.Count));
    }

    /// <summary>Admits and carries out a Trash recovery operation; a repeated key returns the operation as it stands.</summary>
    /// <exception cref="AdmissionRefusedException">The kind or root is unknown, the key belongs to another request, or the generation is stale.</exception>
    public async Task<RemoteRecoveryOutcome> AdmitTrashRecoveryAsync(string kind, int rootId, string idempotencyKey, string payload, string? caller, long? expectedGeneration, CancellationToken cancellationToken)
    {
        if (!TrashRecoveryKinds.Contains(kind))
        {
            throw new AdmissionRefusedException("unknown_operation", $"Unknown Trash action: {kind}");
        }

        var runtime = Runtime(rootId);
        if (kind == "purge")
        {
            payload = PurgeTickets.RedactTicket(payload);
        }

        await _admissions.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var admission = _journal.Operations.Admit(kind, rootId, idempotencyKey, payload, caller, expectedGeneration, Time.GetUtcNow());
            if (!admission.IsNew)
            {
                return new RemoteRecoveryOutcome(admission.Operation);
            }

            Step?.Invoke($"{kind}:admitted");

            var operation = admission.Operation;
            var args = JsonNode.Parse(payload) as JsonObject ?? [];
            string? ticket = null;
            try
            {
                var result = kind switch
                {
                    "restore_trashed" => await RestoreTrashedAsync(runtime, args, cancellationToken).ConfigureAwait(false),
                    "reclaim_recovery" => await ReclaimAsync(runtime, args, cancellationToken).ConfigureAwait(false),
                    "restore_to" => await RestoreToAsync(runtime, args, cancellationToken).ConfigureAwait(false),
                    "mint_purge_ticket" => await MintAsync(runtime, args, minted => ticket = minted, cancellationToken).ConfigureAwait(false),
                    _ => await PurgeAsync(runtime, args, cancellationToken).ConfigureAwait(false),
                };
                _journal.Operations.SetState(operation.OperationId, OperationState.Completed, result, Time.GetUtcNow());
            }
            catch (RecoveryActionException exception)
            {
                _journal.Operations.SetState(operation.OperationId, OperationState.Failed, $"{exception.Code}: {exception.Message}", Time.GetUtcNow());
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _journal.Operations.SetState(operation.OperationId, OperationState.Failed, $"remote_failed: Couldn't complete the Proton Drive request: {exception.Message}", Time.GetUtcNow());
            }

            return new RemoteRecoveryOutcome(_journal.Operations.Find(operation.OperationId)!, ticket);
        }
        finally
        {
            _admissions.Release();
        }
    }

    /// <summary>
    /// Marks a Trash recovery operation found admitted but unfinished at start as failed: it was cut short and its effect
    /// on Proton is unknown, so it is never carried out again on its own.
    /// </summary>
    private void FailInterruptedTrashRecovery(OperationRecord operation) =>
        _journal.Operations.SetState(
            operation.OperationId,
            OperationState.Failed,
            "interrupted: The service stopped before the outcome was saved. Check this folder's Trash and kept copies before trying again",
            Time.GetUtcNow());

    private RootRuntime Runtime(int rootId) =>
        _roots.TryGetValue(rootId, out var runtime) ? runtime : throw new AdmissionRefusedException("unknown_root", $"No running synced folder has the number {rootId}");

    private static IRemoteTrash TrashOf(RootRuntime runtime) =>
        runtime.Remote.Trash ?? throw new AdmissionRefusedException("unsupported", "Trash actions aren't available for this Proton Drive folder");

    private static IRemoteInspector InspectorOf(RootRuntime runtime) =>
        runtime.Remote.Inspector ?? throw new AdmissionRefusedException("unsupported", "This Proton Drive folder can't be checked");

    /// <summary>Restores one object of the root's Trash to the folder it came from, refusing a name another object holds there.</summary>
    private static async Task<string> RestoreTrashedAsync(RootRuntime runtime, JsonObject args, CancellationToken cancellationToken)
    {
        var id = Required(args, "node_id");
        var trashed = (await TrashOf(runtime).ListAsync(cancellationToken).ConfigureAwait(false)).SingleOrDefault(candidate => candidate.Id == id)
            ?? throw new RecoveryActionException("stale_target", "Couldn't find this item in this synced folder's Trash. It may already have been restored or deleted");
        if (trashed.Name is null)
        {
            throw new RecoveryActionException("stale_target", "Couldn't decrypt this item's name, so its restore location couldn't be checked");
        }

        var occupant = await InspectorOf(runtime).FindChildAsync(trashed.ParentId, trashed.Name, cancellationToken).ConfigureAwait(false);
        if (occupant.Kind == RemoteLookupKind.Live)
        {
            throw new RecoveryActionException("path_occupied", $"Something already exists at {trashed.Path ?? trashed.Name}. Nothing was restored");
        }

        if (occupant.Kind == RemoteLookupKind.Unreadable)
        {
            throw new RecoveryActionException("remote_unreadable", "The original folder couldn't be read or is in Trash. Restore that folder first");
        }

        await TrashOf(runtime).RestoreAsync(id, cancellationToken).ConfigureAwait(false);
        return $"Restored {trashed.Path ?? trashed.Name} in Proton Drive. It will return to the synced folder when sync checks again";
    }

    /// <summary>
    /// Removes a recovery entry for good only when every file in it was retired with a copy in Proton, that copy is still
    /// in Trash with the same verified bytes, the file is unchanged since it retired, and no conflict waits on the entry.
    /// The local bytes are proved twice: before Proton is asked, against the retirement, and again at the moment each file
    /// is removed, under a lease that no other open of the file can share, against the same state, so a write that lands
    /// while Proton answers keeps the file.
    /// </summary>
    private async Task<string> ReclaimAsync(RootRuntime runtime, JsonObject args, CancellationToken cancellationToken)
    {
        var entryId = Required(args, "entry_id");
        var original = Required(args, "original_path");
        var entry = runtime.Local.Recoveries.Entries().SingleOrDefault(candidate => candidate.Id == entryId)
            ?? throw new RecoveryActionException("unknown_entry", "Couldn't find this kept copy. It may already have been removed");
        if (entry.Manifest.OriginalPath != original)
        {
            throw new RecoveryActionException("stale_target", $"This kept copy is for {entry.Manifest.OriginalPath}, but the request named {original}. Check the kept copies again");
        }

        if (_journal.Conflicts.Open(runtime.Root.Id).Any(conflict => EntryOf(conflict.RecoveryPath) == entryId))
        {
            throw new RecoveryActionException("conflict_open", "Resolve this kept copy's conflict before freeing its space");
        }

        var inspector = InspectorOf(runtime);
        var files = runtime.Local.Recoveries.Files(entryId);
        foreach (var file in files)
        {
            var digest = Convert.ToHexStringLower(file.Sha1.Span);
            var proof = _journal.Retirements.Find(runtime.Root.Id, file.ObjectId);
            if (proof is not { } retired || retired.LocalSha1 != digest)
            {
                throw new RecoveryActionException("not_proved", $"Couldn't confirm a matching copy of {file.RelativePath} in Proton Drive. The kept file won't be removed");
            }

            var copy = await inspector.GetNodeAsync(retired.RemoteId, cancellationToken).ConfigureAwait(false);
            if (copy is not { Kind: RemoteLookupKind.Trashed, Node.ClaimedSha1: { } claimed } || Convert.ToHexStringLower(claimed.Span) != digest)
            {
                throw new RecoveryActionException("not_proved", $"The copy of {file.RelativePath} in Proton Drive Trash no longer matches. The kept file won't be removed");
            }
        }

        var (removed, stopped) = runtime.Local.Recoveries.Reclaim(entryId, original, files);
        _journal.Retirements.Forget(runtime.Root.Id, WithNoNameLeft(files, removed));
        if (stopped is not null)
        {
            throw new RecoveryActionException(stopped.Code, $"{stopped.Message}; {removed.Count} of {files.Count} kept files were removed before this stopped");
        }

        return $"Freed space for {original}: {(files.Count == 1 ? "1 file had a matching copy" : $"{files.Count} files had matching copies")} in Proton Drive Trash";
    }

    /// <summary>
    /// Of the files whose names were removed from a kept entry, those left with no name at all. One with a name in another
    /// kept entry still needs the proof of its copy in Proton's Trash for that entry.
    /// </summary>
    /// <param name="files">The entry's files as they stood before the removal, one for each name.</param>
    /// <param name="removed">The identity of the file behind each name removed.</param>
    private static IEnumerable<long> WithNoNameLeft(IReadOnlyList<LocalFileState> files, IEnumerable<long> removed)
    {
        var names = files.DistinctBy(file => file.ObjectId).ToDictionary(file => file.ObjectId, file => file.LinkCount);
        return removed.CountBy(identity => identity).Where(file => file.Value >= names[file.Key]).Select(file => file.Key);
    }

    /// <summary>
    /// Downloads a remote folder of the root, or the whole root, into a new directory inside an existing destination
    /// outside every root, replacing nothing, through a <see cref="ConfinedDestination"/>. Every name from the remote is
    /// written as one path component or not at all: an object whose name is not one component is skipped and counted,
    /// never followed. Each file is checked against the digest Proton holds verified before it takes its name.
    /// </summary>
    /// <remarks>
    /// Each folder's listing and each file's download, on the way down the remote path and within the folder restored, that
    /// fails with a code saying nothing about its object is tried again, a bounded number of times, through
    /// <see cref="RestoreStepAsync{T}"/>. A restore that still fails partway leaves what it already wrote in its new
    /// directory and says so in its result, with the count of files written and where, so the partial restore is never
    /// mistaken for a complete one or for nothing.
    /// </remarks>
    private async Task<string> RestoreToAsync(RootRuntime runtime, JsonObject args, CancellationToken cancellationToken)
    {
        var remotePath = OptionalString(args, "remote_path") ?? string.Empty;
        using var destination = ConfinedDestination.Open(Required(args, "destination"), _registry.Roots().Select(root => root.Binding.Path));

        var client = runtime.Remote.Client;
        var folder = NodeInfo<string>.Directory().WithId(runtime.Remote.RootId);
        var segments = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            var parent = folder;
            var children = await RestoreStepAsync(runtime, "listing of a folder", () => ChildrenAsync(client, parent, cancellationToken), cancellationToken).ConfigureAwait(false);
            folder = children.LastOrDefault(child => child.IsDirectory() && child.Name == segment)
                ?? throw new RecoveryActionException("stale_target", $"No folder was found at {remotePath} inside the synced folder");
        }

        using var target = destination.CreateDirectory(segments.Length == 0 ? Path.GetFileName(runtime.Root.Binding.Path) : segments[^1]);
        var files = 0;
        var skipped = 0;
        var skippedFolders = 0;
        long bytes = 0;
        // Each folder is restored whole before its next sibling, and its directory stays open only while it is being
        // filled, so the restore holds one directory for each level it has descended, never one for each folder it has
        // made: a tree of tens of thousands of folders costs as many descriptors as a tree of one.
        var open = new Stack<RestoreLevel>();
        try
        {
            open.Push(new RestoreLevel(target, await RestoreStepAsync(runtime, "listing of a folder", () => ChildrenAsync(client, folder, cancellationToken), cancellationToken).ConfigureAwait(false), owned: false));
            while (open.TryPeek(out var level))
            {
                if (level.Next == level.Children.Count)
                {
                    open.Pop().Dispose();
                    continue;
                }

                var child = level.Children[level.Next++];
                try
                {
                    ConfinedDestination.Validate(child.Name);
                }
                catch (RecoveryActionException)
                {
                    // A folder skipped here is never listed, so everything beneath it is left out with it.
                    skipped++;
                    skippedFolders += child.IsDirectory() ? 1 : 0;
                    continue;
                }

                if (child.IsDirectory())
                {
                    var into = level.Into.CreateDirectory(child.Name);
                    try
                    {
                        open.Push(new RestoreLevel(into, await RestoreStepAsync(runtime, "listing of a folder", () => ChildrenAsync(client, child, cancellationToken), cancellationToken).ConfigureAwait(false), owned: true));
                    }
                    catch
                    {
                        into.Dispose();
                        throw;
                    }

                    continue;
                }

                bytes += await RestoreStepAsync(runtime, "download of a file", () => DownloadAsync(client, child, level.Into, cancellationToken), cancellationToken).ConfigureAwait(false);
                files++;
            }
        }
        catch (Exception exception) when (exception is RecoveryActionException or FileSystemClientException<string> or IOException)
        {
            var code = exception is RecoveryActionException refused ? refused.Code : "partial_restore";
            throw new RecoveryActionException(code, $"Restore stopped after writing {Counted(files, "file", "files")} ({Counted(bytes, "byte", "bytes")}) to {target.Path}. Everything it wrote was kept: {exception.Message}");
        }
        finally
        {
            while (open.TryPop(out var left))
            {
                left.Dispose();
            }
        }

        var folders = skippedFolders switch
        {
            0 => string.Empty,
            1 => ", one of them a folder, whose contents weren't restored either",
            _ => $", {skippedFolders} of them folders, whose contents weren't restored either",
        };
        var unsupported = skipped switch
        {
            0 => string.Empty,
            1 when skippedFolders == 1 => "; 1 folder had a name that couldn't be used and wasn't restored, nor were its contents",
            1 => "; 1 item had a name that couldn't be used and wasn't restored",
            _ => $"; {skipped} items had names that couldn't be used and weren't restored{folders}",
        };
        return $"Restored {(segments.Length == 0 ? "the synced folder" : remotePath)} to {target.Path}: {Counted(files, "file", "files")}, {Counted(bytes, "byte", "bytes")}{unsupported}";
    }

    /// <summary>
    /// Runs one step of a restore, and runs it again after each of <see cref="RestoreRetryWaits"/> in turn while it fails
    /// with a code saying nothing about its object, writing each retry and its failure to <see cref="LifecycleLog"/>. Any
    /// other failure, and the failure of the last try, reaches the caller unchanged.
    /// </summary>
    /// <remarks>
    /// The step must leave nothing behind when it fails: a listing is gathered whole before it is used, and a download
    /// takes its name only once its bytes are written and checked, so each try starts from nothing.
    /// </remarks>
    private async Task<T> RestoreStepAsync<T>(RootRuntime runtime, string step, Func<Task<T>> run, CancellationToken cancellationToken)
    {
        var waits = RestoreRetryWaits;
        for (var tried = 0; ; tried++)
        {
            try
            {
                return await run().ConfigureAwait(false);
            }
            catch (FileSystemClientException<string> exception) when (tried < waits.Count && SaysNothingOfItsObject(exception.ErrorCode))
            {
                var wait = waits[tried];
                LifecycleLog?.Invoke(string.Create(CultureInfo.InvariantCulture, $"root {runtime.Root.Id} {runtime.Root.Binding.Path}: a restore's {step} failed and is tried again in {wait.TotalSeconds:0.##} s: {exception.Message}"));
                await Task.Delay(wait, Time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Whether a remote failure's code says nothing about the object asked for, so the same request may pass later: an
    /// unrecognised failure, as an HTTP 401 from Proton maps, the link or the servers failing, a timeout, or a rate limit.
    /// </summary>
    private static bool SaysNothingOfItsObject(FileSystemErrorCode code) =>
        code is FileSystemErrorCode.Unknown or FileSystemErrorCode.NetworkError or FileSystemErrorCode.Offline
            or FileSystemErrorCode.ServerError or FileSystemErrorCode.TimedOut or FileSystemErrorCode.RateLimited;

    private static async Task<List<NodeInfo<string>>> ChildrenAsync(IFileSystemClient<string> client, NodeInfo<string> folder, CancellationToken cancellationToken)
    {
        var children = new List<NodeInfo<string>>();
        await foreach (var child in client.EnumerateAsync(folder, cancellationToken).ConfigureAwait(false))
        {
            children.Add(child);
        }

        return children;
    }

    /// <summary>One folder of a restore being filled: where it is written, what it holds, and how far it has got.</summary>
    private sealed class RestoreLevel(ConfinedDestination into, List<NodeInfo<string>> children, bool owned) : IDisposable
    {
        public ConfinedDestination Into { get; } = into;

        public List<NodeInfo<string>> Children { get; } = children;

        public int Next { get; set; }

        public void Dispose()
        {
            if (owned)
            {
                Into.Dispose();
            }
        }
    }

    private static async Task<long> DownloadAsync(IFileSystemClient<string> client, NodeInfo<string> file, ConfinedDestination into, CancellationToken cancellationToken)
    {
        await using var source = await client.OpenFileForReadingAsync(file, cancellationToken).ConfigureAwait(false);
        var checksum = await source.GetContentChecksumAsync(cancellationToken).ConfigureAwait(false);
        var expected = checksum is { Sha1Verified: true, Sha1: { } sha1 } ? sha1 : (ReadOnlyMemory<byte>?)null;
        var (bytes, _) = await into.WriteFileAsync(file.Name, source.CopyContentToAsync, expected, cancellationToken).ConfigureAwait(false);
        return bytes;
    }

    /// <summary>Mints a purge ticket when the plan still holds and the confirmation repeats it; the ticket leaves only through the outcome.</summary>
    private async Task<string> MintAsync(RootRuntime runtime, JsonObject args, Action<string> issue, CancellationToken cancellationToken)
    {
        var ids = Ids(args);
        var planDigest = Required(args, "plan_digest");
        var (_, digest) = await PurgePlanAsync(runtime, ids, cancellationToken).ConfigureAwait(false)
            ?? throw new RecoveryActionException("stale_plan", "An item selected for permanent deletion is no longer in this synced folder's Trash. Review the selection again");
        if (digest != planDigest)
        {
            throw new RecoveryActionException("stale_plan", "The selected items in Trash have changed. Review the selection again");
        }

        if (OptionalString(args, "confirmation") != Confirmation(ids.Count))
        {
            throw new RecoveryActionException("confirmation_required", $"To allow permanent deletion, enter '{Confirmation(ids.Count)}'");
        }

        issue(_journal.PurgeTickets.Mint(runtime.Root.Id, digest, ids, Time.GetUtcNow()));
        return $"Created a single-use deletion code for {ids.Count} items in Trash. It is shown only once";
    }

    /// <summary>Deletes for good exactly the objects a ticket names, when the ticket is unused and its plan still describes the Trash.</summary>
    private async Task<string> PurgeAsync(RootRuntime runtime, JsonObject args, CancellationToken cancellationToken)
    {
        var taken = _journal.PurgeTickets.Take(Required(args, PurgeTickets.DigestArgument), runtime.Root.Id, Time.GetUtcNow())
            ?? throw new RecoveryActionException("ticket_refused", "This deletion code doesn't match an unused code for this synced folder from the last hour. Request a new code for exactly the items to delete");
        var plan = await PurgePlanAsync(runtime, taken.RemoteIds, cancellationToken).ConfigureAwait(false);
        if (plan is not { Digest: var digest } || digest != taken.PlanDigest)
        {
            throw new RecoveryActionException("stale_plan", "The selected items in Trash have changed. Nothing was deleted. This deletion code has been used up");
        }

        await TrashOf(runtime).DeleteForGoodAsync(taken.RemoteIds, cancellationToken).ConfigureAwait(false);
        return $"Permanently deleted {taken.RemoteIds.Count} items from Proton Drive Trash";
    }

    /// <summary>The plan for exactly these objects, in identity order, or null when one of them is not in the root's Trash.</summary>
    private static async Task<(JsonObject Plan, string Digest)?> PurgePlanAsync(RootRuntime runtime, IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        if (nodeIds.Count == 0 || nodeIds.Distinct(StringComparer.Ordinal).Count() != nodeIds.Count)
        {
            return null;
        }

        var listed = (await TrashOf(runtime).ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(trashed => trashed.Id, StringComparer.Ordinal);
        var objects = new JsonArray();
        foreach (var id in nodeIds.Order(StringComparer.Ordinal))
        {
            if (!listed.TryGetValue(id, out var trashed))
            {
                return null;
            }

            objects.Add(new JsonObject
            {
                ["id"] = trashed.Id,
                ["path"] = trashed.Path,
                ["directory"] = trashed.IsDirectory,
                ["size"] = trashed.Size,
                ["sha1"] = trashed.Sha1,
                ["trashed_at"] = trashed.TrashedAt,
            });
        }

        var plan = new JsonObject { ["root_id"] = runtime.Root.Id, ["objects"] = objects };
        return (plan, Hash(plan.ToJsonString()));
    }

    private static string Confirmation(int count) => string.Create(CultureInfo.InvariantCulture, $"permanently delete {count} objects from Proton Trash");

    private static List<string> Ids(JsonObject args) =>
        args["node_ids"] is JsonArray array && array.Count > 0 && array.All(item => item is JsonValue value && value.TryGetValue<string>(out var id) && id.Length > 0)
            ? [.. array.Select(item => item!.GetValue<string>())]
            : throw new RecoveryActionException("invalid_arguments", "node_ids must name at least one item");

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
