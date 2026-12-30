using System.Collections.Concurrent;
using DriveLinux.Local;
using DriveLinux.Testing;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The recovery actions that reach Proton's Trash, and the reclaim of recovery entries proved in it, each an admitted
/// operation acting only on what it reads again when it acts.
/// </summary>
public sealed class TrashRecoveryTests
{
    /// <summary>An object deleted locally is listed in Trash and restored by its identity as a new generation, returning to the root.</summary>
    [Fact]
    public async Task RestoreFromTrashReturnsTheObjectAsANewGeneration()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        File.Delete(Path.Combine(world.RootPath("r"), "a.txt"));
        await world.PassAsync();

        var trashed = Assert.Single(await world.Driver!.TrashAsync(root.Id, Cancel));
        Assert.Equal(("a.txt", false), (trashed.Path, trashed.IsDirectory));
        var before = world.Driver.Journal.Operations.Generation(root.Id);

        var outcome = await Admit(world, root, "restore_trashed", $$"""{"node_id":"{{trashed.Id}}"}""");
        Assert.Equal(OperationState.Completed, outcome.Operation.State);
        Assert.True(outcome.Operation.Generation > before);
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        Assert.Equal(Content("a", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "a.txt"), Cancel));
        Assert.Empty(await world.Driver.TrashAsync(root.Id, Cancel));
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>A restore into a place another object now holds is refused with nothing changed, and a stale identity is refused too.</summary>
    [Fact]
    public async Task RestoreIntoAnOccupiedPlaceIsRefused()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        File.Delete(Path.Combine(world.RootPath("r"), "a.txt"));
        await world.PassAsync();
        var trashed = Assert.Single(await world.Driver!.TrashAsync(root.Id, Cancel));
        world.Write("r", "a.txt", Content("a", 2));
        await world.PassAsync();

        var refused = await Admit(world, root, "restore_trashed", $$"""{"node_id":"{{trashed.Id}}"}""");
        Assert.Equal(OperationState.Failed, refused.Operation.State);
        Assert.StartsWith("path_occupied", refused.Operation.Result, StringComparison.Ordinal);
        Assert.Equal(trashed.Id, Assert.Single(await world.Driver.TrashAsync(root.Id, Cancel)).Id);

        var stale = await Admit(world, root, "restore_trashed", """{"node_id":"no-such-node"}""", key: "stale");
        Assert.StartsWith("stale_target", stale.Operation.Result, StringComparison.Ordinal);
    }

    /// <summary>
    /// A file retired by a web deletion is reclaimed once its copy is proved in Trash with the same bytes; an entry under
    /// an open conflict, and one whose copy was deleted for good, are refused and kept. A reclaimed or discarded entry's
    /// retirements go with it, so a later object given the same identity inherits none.
    /// </summary>
    [Fact]
    public async Task ReclaimNeedsTheBytesProvedInTrash()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "plain.txt", Content("plain", 1));
        world.Write("r", "edited.txt", Content("edited", 1));
        world.Write("r", "purged.txt", Content("purged", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        world.WebDelete(root, "plain.txt");
        world.Write("r", "edited.txt", Content("edited", 2, 3000));
        world.WebDelete(root, "edited.txt");
        world.WebDelete(root, "purged.txt");
        await world.PassAsync();
        var entries = world.Driver!.LocalClient(root.Id).Recoveries.Entries();
        RecoveryEntry Entry(string name) => entries.Single(entry => entry.Manifest.OriginalPath == name);
        long Identity(string name) => Assert.Single(world.Driver.LocalClient(root.Id).Recoveries.Files(Entry(name).Id)).ObjectId;
        var (plain, purged) = (Identity("plain.txt"), Identity("purged.txt"));
        Assert.NotNull(world.Driver.Journal.Retirements.Find(root.Id, plain));
        Assert.NotNull(world.Driver.Journal.Retirements.Find(root.Id, purged));
        var purgedCopy = world.RemoteTree(root).TrashedRoots().Single(node => node.Name == "purged.txt");
        world.RemoteTree(root).Purge(purgedCopy);

        var reclaimed = await Admit(world, root, "reclaim_recovery", $$"""{"entry_id":"{{Entry("plain.txt").Id}}","original_path":"plain.txt"}""", key: "plain");
        Assert.Equal(OperationState.Completed, reclaimed.Operation.State);

        var conflicted = await Admit(world, root, "reclaim_recovery", $$"""{"entry_id":"{{Entry("edited.txt").Id}}","original_path":"edited.txt"}""", key: "edited");
        Assert.StartsWith("conflict_open", conflicted.Operation.Result, StringComparison.Ordinal);

        var unproved = await Admit(world, root, "reclaim_recovery", $$"""{"entry_id":"{{Entry("purged.txt").Id}}","original_path":"purged.txt"}""", key: "purged");
        Assert.StartsWith("not_proved", unproved.Operation.Result, StringComparison.Ordinal);

        var left = world.Driver.LocalClient(root.Id).Recoveries.Entries().Select(entry => entry.Manifest.OriginalPath).Order(StringComparer.Ordinal);
        Assert.Equal(["edited.txt", "purged.txt"], left);
        Assert.Null(world.Driver.Journal.Retirements.Find(root.Id, plain));
        Assert.NotNull(world.Driver.Journal.Retirements.Find(root.Id, purged));

        var discarded = world.Driver.Admit("discard_recovery", root.Id, "discard", $$"""{"entry_id":"{{Entry("purged.txt").Id}}","original_path":"purged.txt"}""", "test", expectedGeneration: null);
        Assert.Equal(OperationState.Completed, discarded.State);
        Assert.Null(world.Driver.Journal.Retirements.Find(root.Id, purged));
    }

    /// <summary>
    /// A kept file written through a handle its writer still holds, while reclaim waits on Proton for proof of the copy in
    /// Trash, is never removed: the copy in Trash holds the earlier bytes, so the bytes written since exist only here.
    /// </summary>
    [Fact]
    public async Task ReclaimNeverRemovesBytesWrittenWhileItWaitsOnProton()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "plain.txt", Content("plain", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        world.WebDelete(root, "plain.txt");
        await world.PassAsync();
        var entry = Assert.Single(world.Driver!.LocalClient(root.Id).Recoveries.Entries());
        var kept = Path.Combine(world.RootPath("r"), entry.ObjectPath);
        var written = Content("written", 1);
        await using (var writer = new FileStream(kept, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            world.Inspector(root).BeforeNodeAnswer = _ =>
            {
                writer.Position = 0;
                writer.Write(written);
                writer.SetLength(written.Length);
                writer.Flush(flushToDisk: true);
            };

            var reclaimed = await Admit(world, root, "reclaim_recovery", $$"""{"entry_id":"{{entry.Id}}","original_path":"plain.txt"}""", key: "racing");
            world.Inspector(root).BeforeNodeAnswer = null;
            Assert.NotEqual(OperationState.Completed, reclaimed.Operation.State);
        }

        Assert.Equal(written, await File.ReadAllBytesAsync(kept, Cancel));
        Assert.Single(world.Driver.LocalClient(root.Id).Recoveries.Entries());
    }

    /// <summary>
    /// A kept file its writer still holds open is not reclaimed even when its bytes are unchanged, since nothing can prove
    /// the writer will not write again; once the writer has closed it, the same request reclaims it.
    /// </summary>
    [Fact]
    public async Task ReclaimWaitsForEveryWriterToCloseTheKeptFile()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "plain.txt", Content("plain", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        world.WebDelete(root, "plain.txt");
        await world.PassAsync();
        var entry = Assert.Single(world.Driver!.LocalClient(root.Id).Recoveries.Entries());
        var kept = Path.Combine(world.RootPath("r"), entry.ObjectPath);
        await using (new FileStream(kept, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            var busy = await Admit(world, root, "reclaim_recovery", $$"""{"entry_id":"{{entry.Id}}","original_path":"plain.txt"}""", key: "open");
            Assert.StartsWith("in_use", busy.Operation.Result, StringComparison.Ordinal);
            Assert.Single(world.Driver.LocalClient(root.Id).Recoveries.Entries());
        }

        var reclaimed = await Admit(world, root, "reclaim_recovery", $$"""{"entry_id":"{{entry.Id}}","original_path":"plain.txt"}""", key: "closed");
        Assert.Equal(OperationState.Completed, reclaimed.Operation.State);
        Assert.Empty(world.Driver.LocalClient(root.Id).Recoveries.Entries());
    }

    /// <summary>
    /// Permanent removal needs a plan, a mint that repeats the plan's confirmation, and a ticket used once; it deletes
    /// exactly the objects named, and a ticket whose objects changed deletes nothing.
    /// </summary>
    [Fact]
    public async Task PurgeNeedsAFreshTicketForExactlyThoseObjects()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "x.txt", Content("x", 1));
        world.Write("r", "y.txt", Content("y", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        File.Delete(Path.Combine(world.RootPath("r"), "x.txt"));
        File.Delete(Path.Combine(world.RootPath("r"), "y.txt"));
        await world.PassAsync();
        var listed = await world.Driver!.TrashAsync(root.Id, Cancel);
        var x = listed.Single(trashed => trashed.Name == "x.txt").Id;
        var y = listed.Single(trashed => trashed.Name == "y.txt").Id;

        var (_, digest, confirmation) = await world.Driver.PlanPurgeAsync(root.Id, [x], Cancel);
        Assert.Equal("permanently delete 1 objects from Proton Trash", confirmation);
        var unconfirmed = await Admit(world, root, "mint_purge_ticket", $$"""{"node_ids":["{{x}}"],"plan_digest":"{{digest}}","confirmation":"yes"}""", key: "mint-unconfirmed");
        Assert.StartsWith("confirmation_required", unconfirmed.Operation.Result, StringComparison.Ordinal);
        Assert.Null(unconfirmed.Ticket);

        var minted = await Admit(world, root, "mint_purge_ticket", $$"""{"node_ids":["{{x}}"],"plan_digest":"{{digest}}","confirmation":"{{confirmation}}"}""", key: "mint");
        var ticket = Assert.IsType<string>(minted.Ticket);
        Assert.DoesNotContain(ticket, minted.Operation.Result, StringComparison.Ordinal);

        var forged = await Admit(world, root, "purge", $$"""{"ticket":"{{new string('0', 64)}}"}""", key: "forged");
        Assert.StartsWith("ticket_refused", forged.Operation.Result, StringComparison.Ordinal);
        Assert.Empty(world.Trash(root).Purged);

        var purged = await Admit(world, root, "purge", $$"""{"ticket":"{{ticket}}"}""", key: "purge");
        Assert.Equal(OperationState.Completed, purged.Operation.State);
        Assert.Equal([x], world.Trash(root).Purged);

        // The ticket is shown once and kept nowhere: not in the purge's admitted arguments, nor in any file of the state.
        Assert.DoesNotContain(ticket, world.Driver.Journal.Operations.Payload(purged.Operation.OperationId), StringComparison.Ordinal);
        foreach (var file in Directory.EnumerateFiles(world.StateDirectory, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(ticket, System.Text.Encoding.Latin1.GetString(await File.ReadAllBytesAsync(file, Cancel)), StringComparison.Ordinal);
        }
        Assert.Null(world.RemoteTree(root).FindTrashed(x));
        Assert.Equal(y, Assert.Single(await world.Driver.TrashAsync(root.Id, Cancel)).Id);

        var reused = await Admit(world, root, "purge", $$"""{"ticket":"{{ticket}}"}""", key: "reused");
        Assert.StartsWith("ticket_refused", reused.Operation.Result, StringComparison.Ordinal);

        var (_, yDigest, yConfirmation) = await world.Driver.PlanPurgeAsync(root.Id, [y], Cancel);
        var yTicket = (await Admit(world, root, "mint_purge_ticket", $$"""{"node_ids":["{{y}}"],"plan_digest":"{{yDigest}}","confirmation":"{{yConfirmation}}"}""", key: "mint-y")).Ticket;
        await Admit(world, root, "restore_trashed", $$"""{"node_id":"{{y}}"}""", key: "restore-y");
        var stale = await Admit(world, root, "purge", $$"""{"ticket":"{{yTicket}}"}""", key: "purge-y");
        Assert.StartsWith("stale_plan", stale.Operation.Result, StringComparison.Ordinal);
        Assert.Equal([x], world.Trash(root).Purged);
        Assert.NotNull(world.RemoteTree(root).Find(y));
    }

    /// <summary>
    /// A purge's ticket never enters the journal. A stop just after the purge is admitted, before its ticket is used,
    /// leaves no byte of the ticket in the journal or its write-ahead log; the interrupted purge is failed at the next
    /// start, the unused ticket still purges once, and after it the state directory still holds no trace of it.
    /// </summary>
    [Fact]
    public async Task PurgeTicketNeverReachesTheJournal()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "x.txt", Content("x", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        File.Delete(Path.Combine(world.RootPath("r"), "x.txt"));
        await world.PassAsync();
        var x = Assert.Single(await world.Driver!.TrashAsync(root.Id, Cancel)).Id;
        var (_, digest, confirmation) = await world.Driver.PlanPurgeAsync(root.Id, [x], Cancel);
        var ticket = (await Admit(world, root, "mint_purge_ticket", $$"""{"node_ids":["{{x}}"],"plan_digest":"{{digest}}","confirmation":"{{confirmation}}"}""", key: "mint")).Ticket!;
        world.CrashWhen = point => point == "step:purge:admitted:after:";

        await Assert.ThrowsAsync<CrashedException>(() => Admit(world, root, "purge", $$"""{"ticket":"{{ticket}}"}""", key: "purge"));

        Assert.Empty(FilesHolding(world.CrashedState!, ticket));
        await world.RestartAfterCrashAsync();
        Assert.StartsWith("interrupted", world.Driver!.Journal.Operations.ByKey("purge")!.Result, StringComparison.Ordinal);
        var purged = await Admit(world, root, "purge", $$"""{"ticket":"{{ticket}}"}""", key: "purge-again");
        Assert.Equal(OperationState.Completed, purged.Operation.State);
        Assert.Equal([x], world.Trash(root).Purged);
        Assert.Empty(FilesHolding(world.StateDirectory, ticket));
    }

    /// <summary>A purge that names a ticket's digest instead of the ticket is refused before it is admitted, so reading the ticket table is never enough to purge.</summary>
    [Fact]
    public async Task PurgeNamingADigestIsRefused()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        await world.StartDriverAsync();

        var refused = await Assert.ThrowsAsync<AdmissionRefusedException>(() => Admit(world, root, "purge", $$"""{"ticket_sha256":"{{new string('0', 64)}}"}""", key: "digest"));

        Assert.Equal("invalid_arguments", refused.Code);
        Assert.Null(world.Driver!.Journal.Operations.ByKey("digest"));
    }

    /// <summary>Synchronisation, web deletions, discards and reclaims never delete anything from Proton's Trash for good.</summary>
    [Fact]
    public async Task NothingButAPurgeDeletesForGood()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "local.txt", Content("local", 1));
        world.Write("r", "web.txt", Content("web", 1));
        world.Write("r", "d/inner.txt", Content("inner", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        await world.PassAsync();

        File.Delete(Path.Combine(world.RootPath("r"), "local.txt"));
        world.WebDelete(root, "web.txt");
        world.WebDelete(root, "d");
        await world.PassAsync();
        foreach (var entry in world.Driver!.LocalClient(root.Id).Recoveries.Entries())
        {
            await Admit(world, root, "reclaim_recovery", $$"""{"entry_id":"{{entry.Id}}","original_path":"{{entry.Manifest.OriginalPath}}"}""", key: $"reclaim-{entry.Id}");
        }

        await world.PassAsync();
        Assert.Empty(world.Trash(root).Purged);
        Assert.Equal(3, (await world.Driver.TrashAsync(root.Id, Cancel)).Count);
    }

    /// <summary>A remote folder is restored into a new directory of a named destination outside every root, replacing nothing.</summary>
    [Fact]
    public async Task RestoreToADestinationDownloadsTheFolderAndReplacesNothing()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/x.bin", Content("x", 1));
        world.Write("r", "d/sub/y.bin", Content("y", 1));
        world.Write("r", "z.bin", Content("z", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var destination = Path.Combine(world.Container, "restored");
        Directory.CreateDirectory(destination);

        var done = await Admit(world, root, "restore_to", $$"""{"destination":"{{destination}}","remote_path":"d"}""", key: "restore");
        Assert.Equal(OperationState.Completed, done.Operation.State);
        Assert.Equal(Content("x", 1), await File.ReadAllBytesAsync(Path.Combine(destination, "d", "x.bin"), Cancel));
        Assert.Equal(Content("y", 1), await File.ReadAllBytesAsync(Path.Combine(destination, "d", "sub", "y.bin"), Cancel));
        Assert.False(File.Exists(Path.Combine(destination, "d", "z.bin")));

        var again = await Admit(world, root, "restore_to", $$"""{"destination":"{{destination}}","remote_path":"d"}""", key: "again");
        Assert.StartsWith("destination_occupied", again.Operation.Result, StringComparison.Ordinal);
        var inside = await Admit(world, root, "restore_to", $$"""{"destination":"{{world.RootPath("r")}}","remote_path":"d"}""", key: "inside");
        Assert.StartsWith("destination_inside_root", inside.Operation.Result, StringComparison.Ordinal);
        var missing = await Admit(world, root, "restore_to", $$"""{"destination":"{{destination}}","remote_path":"nowhere"}""", key: "missing");
        Assert.StartsWith("stale_target", missing.Operation.Result, StringComparison.Ordinal);
        Assert.Equal(world.LocalSnapshot("r"), world.RemoteTree(root).Snapshot());
    }

    /// <summary>A folder a restore skips for its name is reported as a folder, so the result says what it holds was left out too.</summary>
    [Fact]
    public async Task RestoreReportsThatASkippedFolderLeavesItsContentsBehind()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/x.bin", Content("x", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var tree = world.RemoteTree(root);
        var skipped = tree.Folder(tree.FindPath(tree.Root, "d")!, "nested/escaped");
        tree.File(skipped, "inside.bin", Content("inside", 1));
        var destination = Path.Combine(world.Container, "restored");
        Directory.CreateDirectory(destination);

        var done = await Admit(world, root, "restore_to", $$"""{"destination":"{{destination}}","remote_path":"d"}""", key: "restore");

        Assert.Equal(OperationState.Completed, done.Operation.State);
        Assert.Contains("1 folder had a name that couldn't be used and wasn't restored, nor were its contents", done.Operation.Result, StringComparison.Ordinal);
    }

    /// <summary>
    /// A restore skips and reports remote objects whose names are not one path component, as a hostile listing could
    /// carry, and writes nothing outside its new directory.
    /// </summary>
    [Fact]
    public async Task RestoreSkipsRemoteNamesThatAreNotOneComponent()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/x.bin", Content("x", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var tree = world.RemoteTree(root);
        var folder = tree.FindPath(tree.Root, "d")!;
        tree.File(folder, "../escaped.bin", Content("escaped", 1));
        tree.File(folder, "nested/escaped.bin", Content("nested", 1));
        var destination = Path.Combine(world.Container, "restored");
        Directory.CreateDirectory(destination);

        var done = await Admit(world, root, "restore_to", $$"""{"destination":"{{destination}}","remote_path":"d"}""", key: "restore");

        Assert.Equal(OperationState.Completed, done.Operation.State);
        Assert.Contains("2 items had names that couldn't be used and weren't restored", done.Operation.Result, StringComparison.Ordinal);
        Assert.Equal(["d"], Directory.GetFileSystemEntries(destination).Select(Path.GetFileName));
        Assert.Equal(["x.bin"], Directory.GetFileSystemEntries(Path.Combine(destination, "d")).Select(Path.GetFileName));
        Assert.False(File.Exists(Path.Combine(world.Container, "escaped.bin")));
    }

    /// <summary>A restore destination that is a symbolic link into a root is refused, and nothing is written into the root.</summary>
    [Fact]
    public async Task RestoreThroughALinkIntoARootIsRefused()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/x.bin", Content("x", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        var link = Path.Combine(world.Container, "alias");
        File.CreateSymbolicLink(link, world.RootPath("r"));
        var before = world.LocalSnapshot("r");

        var refused = await Admit(world, root, "restore_to", $$"""{"destination":"{{link}}","remote_path":"d"}""", key: "alias");

        Assert.StartsWith("invalid_destination", refused.Operation.Result, StringComparison.Ordinal);
        Assert.Equal(before, world.LocalSnapshot("r"));
    }

    /// <summary>
    /// A listing that fails with a code saying nothing about its folder, as an HTTP 401 from Proton maps, is tried again
    /// after a wait, on the way down the remote path, at the folder restored and inside it alike, and the restore completes
    /// with each retry in the service's log.
    /// </summary>
    [Fact]
    public async Task ARestoreTriesAgainAListingThatFailsSayingNothingOfTheFolder()
    {
        await using var world = new DriverWorld();
        var log = new ConcurrentQueue<string>();
        world.LifecycleLog = log.Enqueue;
        var root = world.Register("r");
        world.Write("r", "d/x.bin", Content("x", 1));
        world.Write("r", "d/sub/y.bin", Content("y", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.Driver!.RestoreRetryWaits = QuickRetries;
        var failing = new ConcurrentDictionary<string, int>(StringComparer.Ordinal) { [string.Empty] = 1, ["d"] = 1, ["d/sub"] = 2 };
        world.RemoteClient(root).FailListingPartway = (path, returned) =>
            returned == 0 && failing.TryGetValue(path, out var left) && left > 0 && failing.TryUpdate(path, left - 1, left) ? FileSystemErrorCode.Unknown : null;
        var destination = Path.Combine(world.Container, "restored");
        Directory.CreateDirectory(destination);

        var done = await Admit(world, root, "restore_to", $$"""{"destination":"{{destination}}","remote_path":"d"}""", key: "restore");

        Assert.Equal(OperationState.Completed, done.Operation.State);
        Assert.Equal(["d", "d/sub", "d/sub/y.bin", "d/x.bin"], Entries(destination));
        Assert.Equal(Content("x", 1), await File.ReadAllBytesAsync(Path.Combine(destination, "d", "x.bin"), Cancel));
        Assert.Equal(Content("y", 1), await File.ReadAllBytesAsync(Path.Combine(destination, "d", "sub", "y.bin"), Cancel));
        Assert.True(failing.Values.All(left => left == 0));
        Assert.Equal(4, log.Count(line => line.Contains("a restore's listing of a folder failed and is tried again", StringComparison.Ordinal) && line.Contains("Synthetic Unknown", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A download that fails part-way, or at its opening, with a code saying nothing about the file is tried again from
    /// nothing after a wait: the restore completes, each file holds exactly its bytes, and no temporary file is left.
    /// </summary>
    [Fact]
    public async Task ARestoreTriesAgainADownloadThatFailsSayingNothingOfTheFile()
    {
        await using var world = new DriverWorld();
        var log = new ConcurrentQueue<string>();
        world.LifecycleLog = log.Enqueue;
        var root = world.Register("r");
        world.Write("r", "d/x.bin", Content("x", 1));
        world.Write("r", "d/sub/y.bin", Content("y", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.Driver!.RestoreRetryWaits = QuickRetries;
        var partway = 1;
        var opening = 1;
        world.RemoteClient(root).FailReadPartway = path => path == "d/x.bin" && Interlocked.Exchange(ref partway, 0) == 1 ? FileSystemErrorCode.Unknown : null;
        world.RemoteClient(root).FailBeforeCommit = (operation, path) => operation == "read" && path == "d/sub/y.bin" && Interlocked.Exchange(ref opening, 0) == 1 ? FileSystemErrorCode.ServerError : null;
        var destination = Path.Combine(world.Container, "restored");
        Directory.CreateDirectory(destination);

        var done = await Admit(world, root, "restore_to", $$"""{"destination":"{{destination}}","remote_path":"d"}""", key: "restore");

        Assert.Equal(OperationState.Completed, done.Operation.State);
        Assert.Equal((0, 0), (partway, opening));
        Assert.Equal(["d", "d/sub", "d/sub/y.bin", "d/x.bin"], Entries(destination));
        Assert.Equal(Content("x", 1), await File.ReadAllBytesAsync(Path.Combine(destination, "d", "x.bin"), Cancel));
        Assert.Equal(Content("y", 1), await File.ReadAllBytesAsync(Path.Combine(destination, "d", "sub", "y.bin"), Cancel));
        Assert.Equal(2, log.Count(line => line.Contains("a restore's download of a file failed and is tried again", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A step that fails every try ends the restore as partial after three tries more, each after its wait, the waits being 2,
    /// 10 and 30 seconds unless set otherwise; the file never takes its name and no temporary file is left.
    /// </summary>
    [Fact]
    public async Task ARestoreStepThatFailsEveryTryEndsThePartialRestoreAfterThreeMore()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/x.bin", Content("x", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)], world.Driver!.RestoreRetryWaits);
        world.Driver.RestoreRetryWaits = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300)];
        var tries = 0;
        world.RemoteClient(root).FailReadPartway = path => path == "d/x.bin" && Interlocked.Increment(ref tries) > 0 ? FileSystemErrorCode.Unknown : null;
        var destination = Path.Combine(world.Container, "restored");
        Directory.CreateDirectory(destination);
        var began = TimeProvider.System.GetTimestamp();

        var done = await Admit(world, root, "restore_to", $$"""{"destination":"{{destination}}","remote_path":"d"}""", key: "restore");

        Assert.True(TimeProvider.System.GetElapsedTime(began) >= TimeSpan.FromMilliseconds(600));
        Assert.Equal(OperationState.Failed, done.Operation.State);
        Assert.StartsWith("partial_restore: Restore stopped after writing 0 files", done.Operation.Result, StringComparison.Ordinal);
        Assert.Equal(4, tries);
        Assert.Equal(["d"], Entries(destination));
    }

    /// <summary>A failure that speaks of the file itself, its integrity, its absence or a refusal at the account's role, ends the restore at its first try.</summary>
    [Theory]
    [InlineData(FileSystemErrorCode.IntegrityFailure)]
    [InlineData(FileSystemErrorCode.ObjectNotFound)]
    [InlineData(FileSystemErrorCode.UnauthorizedAccess)]
    public async Task ARestoreFailureThatSpeaksOfTheFileEndsItAtTheFirstTry(FileSystemErrorCode code)
    {
        await using var world = new DriverWorld();
        var log = new ConcurrentQueue<string>();
        world.LifecycleLog = log.Enqueue;
        var root = world.Register("r");
        world.Write("r", "d/x.bin", Content("x", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.Driver!.RestoreRetryWaits = QuickRetries;
        var tries = 0;
        world.RemoteClient(root).FailReadPartway = path => path == "d/x.bin" && Interlocked.Increment(ref tries) > 0 ? code : null;
        var destination = Path.Combine(world.Container, "restored");
        Directory.CreateDirectory(destination);

        var done = await Admit(world, root, "restore_to", $$"""{"destination":"{{destination}}","remote_path":"d"}""", key: "restore");

        Assert.Equal(OperationState.Failed, done.Operation.State);
        Assert.StartsWith("partial_restore", done.Operation.Result, StringComparison.Ordinal);
        Assert.Equal(1, tries);
        Assert.Equal(["d"], Entries(destination));
        Assert.DoesNotContain(log, line => line.Contains("tried again", StringComparison.Ordinal));
    }

    /// <summary>A Trash operation admitted and never finished before a stop is failed at start and never carried out on its own.</summary>
    [Fact]
    public async Task InterruptedTrashRecoveryIsFailedAtStart()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "a.txt", Content("a", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        File.Delete(Path.Combine(world.RootPath("r"), "a.txt"));
        await world.PassAsync();
        var trashed = Assert.Single(await world.Driver!.TrashAsync(root.Id, Cancel));
        var admitted = world.Driver.Journal.Operations.Admit("restore_trashed", root.Id, "cut-short", $$"""{"node_id":"{{trashed.Id}}","root_id":{{root.Id}}}""", "test", null, DateTimeOffset.UtcNow);

        await world.RestartDriverAsync();

        var operation = world.Driver.Journal.Operations.Find(admitted.Operation.OperationId)!;
        Assert.Equal(OperationState.Failed, operation.State);
        Assert.StartsWith("interrupted", operation.Result, StringComparison.Ordinal);
        Assert.Equal(trashed.Id, Assert.Single(await world.Driver.TrashAsync(root.Id, Cancel)).Id);
    }

    /// <summary>Every file under a directory whose bytes hold the text, read whole, the write-ahead log and shared memory included.</summary>
    private static string[] FilesHolding(string directory, string text)
    {
        var needle = System.Text.Encoding.UTF8.GetBytes(text);
        return [.. Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Where(file => File.ReadAllBytes(file).AsSpan().IndexOf(needle) >= 0)];
    }

    /// <summary>Waits between a restore's tries short enough for a test, each still a real wait.</summary>
    private static readonly TimeSpan[] QuickRetries = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)];

    /// <summary>A folder restored, added to and trashed again reads as another trashing, so a ticket minted before cannot reach what was added.</summary>
    [Fact]
    public async Task ATicketForAFolderCannotPurgeWhatWasAddedAfterItWasMinted()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "d/old.txt", Content("old", 1));
        await world.StartDriverAsync();
        await world.PassAsync();
        world.WebDelete(root, "d");
        var folder = world.RemoteTree(root).TrashedRoots().Single(node => node.Name == "d");
        var (_, digest, confirmation) = await world.Driver!.PlanPurgeAsync(root.Id, [folder.Id], Cancel);
        var mint = await Admit(world, root, "mint_purge_ticket", $$"""{"node_ids":["{{folder.Id}}"],"plan_digest":"{{digest}}","confirmation":"{{confirmation}}"}""", key: "mint");
        Assert.Equal(OperationState.Completed, mint.Operation.State);

        var tree = world.RemoteTree(root);
        tree.Restore(folder, tree.Root);
        var added = tree.File(folder, "new.txt", Content("new", 1));
        tree.Remove(folder);
        var (_, after, _) = await world.Driver.PlanPurgeAsync(root.Id, [folder.Id], Cancel);
        var purge = await Admit(world, root, "purge", $$"""{"ticket":"{{mint.Ticket}}"}""", key: "purge");

        Assert.NotEqual(digest, after);
        Assert.StartsWith("stale_plan", purge.Operation.Result, StringComparison.Ordinal);
        Assert.NotNull(tree.FindTrashed(added.Id));
        Assert.Empty(world.Trash(root).Purged);
    }

    /// <summary>An unused ticket is a bearer value for a permanent deletion, so it stands for an hour and no longer.</summary>
    [Fact]
    public async Task AnUnusedTicketLastsAnHour()
    {
        await using var world = new DriverWorld();
        world.Register("r");
        await world.StartDriverAsync();
        var tickets = world.Driver!.Journal.PurgeTickets;
        var minted = new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
        string Digest(string ticket) => System.Text.Json.Nodes.JsonNode.Parse(PurgeTickets.RedactTicket($$"""{"ticket":"{{ticket}}"}"""))![PurgeTickets.DigestArgument]!.GetValue<string>();

        var late = tickets.Mint(1, "plan", ["node"], minted);
        var inTime = tickets.Mint(1, "plan", ["node"], minted);

        Assert.Null(tickets.Take(Digest(late), 1, minted + TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1)));
        Assert.NotNull(tickets.Take(Digest(inTime), 1, minted + TimeSpan.FromMinutes(59)));
    }

    /// <summary>A ticket past its life can never be taken, so minting another forgets it rather than keeping it for ever.</summary>
    [Fact]
    public async Task AnExpiredTicketIsForgottenWhenAnotherIsMinted()
    {
        await using var world = new DriverWorld();
        world.Register("r");
        await world.StartDriverAsync();
        var journal = world.Driver!.Journal;
        var minted = new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
        long Held()
        {
            lock (journal.Gate)
            {
                using var command = journal.Connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM purge_tickets";
                return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        journal.PurgeTickets.Mint(1, "plan", ["node"], minted);
        journal.PurgeTickets.Mint(1, "plan", ["node"], minted + TimeSpan.FromMinutes(59));
        Assert.Equal(2, Held());

        journal.PurgeTickets.Mint(1, "plan", ["node"], minted + PurgeTickets.Lifetime + TimeSpan.FromSeconds(1));

        Assert.Equal(2, Held());
    }

    private static Task<RemoteRecoveryOutcome> Admit(DriverWorld world, RegisteredRoot root, string kind, string payload, string key = "only") =>
        world.Driver!.AdmitTrashRecoveryAsync(kind, root.Id, key, payload, "test", null, Cancel);

    /// <summary>Every entry beneath a directory by its path from it, temporary files included, in ordinal order.</summary>
    private static List<string> Entries(string directory) =>
        [.. Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Select(entry => Path.GetRelativePath(directory, entry)).Order(StringComparer.Ordinal)];
}

/// <summary>The serialised collection for tests that change a limit of the whole process.</summary>
[CollectionDefinition(nameof(ProcessLimits), DisableParallelization = true)]
public sealed class ProcessLimits;

/// <summary>
/// A restore under the process's descriptor limit: it holds a directory open for each level it has descended, never one
/// for each folder it has made, so a folder of more subfolders than the process may hold descriptors is restored whole.
/// </summary>
[Collection(nameof(ProcessLimits))]
public sealed class RestoreDescriptorTests
{
    [Fact]
    public async Task AFolderOfMoreSubfoldersThanTheDescriptorLimitIsRestoredWhole()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        for (var index = 0; index < 600; index++)
        {
            world.Write("r", $"wide/d{index:000}/f.bin", Content($"f{index}", 1, 64));
        }

        await world.StartDriverAsync();
        for (var pass = 0; pass < 3; pass++)
        {
            await world.PassAsync();
        }

        Assert.NotNull(world.RemoteTree(root).FindPath(world.RemoteTree(root).Root, "wide/d599/f.bin"));
        var destination = Path.Combine(world.Container, "restored");
        Directory.CreateDirectory(destination);

        RemoteRecoveryOutcome done;
        using (Os.LowerDescriptorLimit((ulong)Directory.GetFiles("/proc/self/fd").Length + 200))
        {
            done = await world.Driver!.AdmitTrashRecoveryAsync("restore_to", root.Id, "restore", $$"""{"destination":"{{destination}}","remote_path":"wide"}""", "test", null, Cancel);
        }

        Assert.Equal(OperationState.Completed, done.Operation.State);
        Assert.Equal(600, Directory.GetFiles(Path.Combine(destination, "wide"), "f.bin", SearchOption.AllDirectories).Length);
        for (var index = 0; index < 600; index++)
        {
            Assert.Equal(Content($"f{index}", 1, 64), await File.ReadAllBytesAsync(Path.Combine(destination, "wide", $"d{index:000}", "f.bin"), Cancel));
        }
    }
}
